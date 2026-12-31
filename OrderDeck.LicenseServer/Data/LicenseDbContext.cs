using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.Logging;
using OrderDeck.LicenseServer.Domain;
using OrderDeck.LicenseServer.Domain.Bank;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.Shared.Text;

namespace OrderDeck.LicenseServer.Data;

// Non-sealed so LicenseReadOnlyDbContext can derive — see the Phase 5e HA work.
// All other DbContexts in this project should still be sealed; only this one
// is intentionally extensible.
public class LicenseDbContext : DbContext
{
    public LicenseDbContext(DbContextOptions<LicenseDbContext> options) : base(options) { }

    /// <summary>
    /// Bağlam düzeyindeki seçenekler. Burada, çünkü DI kaydı (Program.cs), test
    /// fabrikaları ve doğrudan <c>new LicenseDbContext(options)</c> kuran her yer
    /// buradan geçer — modelin bir özelliği kayıt yerine bağlı kalmasın.
    /// </summary>
    protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
    {
        // WpfCustomerProjection'ın kopya filtresi (MergedIntoId == null) ile
        // CustomerBalance / CustomerBalanceTransaction'ın ZORUNLU WpfCustomer
        // gezinmesi EF'in "filtrelenen zorunlu uç" uyarısını doğurur: gezinme
        // birleşimi (Include / gezinmeyle Select) kopyaya bağlı satırları gizler.
        // İSTENEN davranış: kopyanın bakiye satırı birleştirmede sıfırlanıp
        // tutulur, hareketleri asıl kayda taşınır (CustomerIdentityMerger) — o
        // sıfır satırın gezinme birleşimlerinde görünmemesi doğru. (Bugün bu
        // gezinmeler hiçbir sorguda kullanılmıyor; yalnız FK eşlemesi.)
        //
        // SaveChangesFailed Debug'a: EF bu kayıtta istisnanın iletisini yazar ve
        // tekil indeks ihlalinin iletisi anahtarın DEĞERİNİ taşır — kimlik
        // indeksinde (B1) küçük harfli kullanıcı adı. O ihlal artık beklenen ve
        // ele alınan bir yarış (sync ucu, Shopper kayıt/katılma); ele alınan
        // hatayı kodumuz kişisel veri olmadan günlükler, ele alınmayan istisnayı
        // ise host (istek/iş hata günlüğü) yine yazar. Kesmeciler (interceptor)
        // düzeyden bağımsız çağrılmaya devam eder.
        optionsBuilder.ConfigureWarnings(w => w
            .Ignore(CoreEventId.PossibleIncorrectRequiredNavigationWithQueryFilterInteractionWarning)
            .Log((CoreEventId.SaveChangesFailed, LogLevel.Debug)));
    }

    public DbSet<Customer> Customers => Set<Customer>();
    public DbSet<AdminUser> AdminUsers => Set<AdminUser>();
    public DbSet<Sku> Skus => Set<Sku>();
    public DbSet<License> Licenses => Set<License>();
    public DbSet<Activation> Activations => Set<Activation>();
    public DbSet<EmailConfirmationToken> EmailConfirmationTokens => Set<EmailConfirmationToken>();
    public DbSet<AuditLogEntry> AuditLogs => Set<AuditLogEntry>();
    public DbSet<EmailLog> EmailLogs => Set<EmailLog>();
    public DbSet<PasswordResetToken> PasswordResetTokens => Set<PasswordResetToken>();
    public DbSet<IntakeFormConfig> IntakeFormConfigs => Set<IntakeFormConfig>();
    public DbSet<IntakeFormSubmission> IntakeFormSubmissions => Set<IntakeFormSubmission>();
    public DbSet<CustomerBackup> CustomerBackups => Set<CustomerBackup>();
    public DbSet<BackupQuotaCounter> BackupQuotaCounters => Set<BackupQuotaCounter>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<PushDevice> PushDevices => Set<PushDevice>();
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<Shipment> Shipments => Set<Shipment>();
    public DbSet<StreamSession> StreamSessions => Set<StreamSession>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OperatorUser> OperatorUsers => Set<OperatorUser>();
    public DbSet<OperatorRefreshSession> OperatorRefreshSessions => Set<OperatorRefreshSession>();
    public DbSet<OperatorRefreshToken> OperatorRefreshTokens => Set<OperatorRefreshToken>();
    public DbSet<WhatsAppTemplateSettings> WhatsAppTemplateSettings => Set<WhatsAppTemplateSettings>();
    public DbSet<BroadcastPost> BroadcastPosts => Set<BroadcastPost>();
    public DbSet<Shopper> Shoppers => Set<Shopper>();
    public DbSet<ShopperBroadcasterLink> ShopperBroadcasterLinks => Set<ShopperBroadcasterLink>();
    public DbSet<WpfCustomerProjection> WpfCustomerProjections => Set<WpfCustomerProjection>();
    public DbSet<CustomerUsernameAlias> CustomerUsernameAliases => Set<CustomerUsernameAlias>();
    public DbSet<CustomerUsernameFixRecord> CustomerUsernameFixRecords => Set<CustomerUsernameFixRecord>();
    public DbSet<CustomerUsernameFixSubmission> CustomerUsernameFixSubmissions => Set<CustomerUsernameFixSubmission>();
    public DbSet<WpfReplica> WpfReplicas => Set<WpfReplica>();
    public DbSet<SalesLegacyTrace> SalesLegacyTraces => Set<SalesLegacyTrace>();
    public DbSet<LicenseShippingSettings> LicenseShippingSettings => Set<LicenseShippingSettings>();
    public DbSet<DataControllerProfile> DataControllerProfiles => Set<DataControllerProfile>();
    public DbSet<DataControllerProfileVersion> DataControllerProfileVersions => Set<DataControllerProfileVersion>();
    public DbSet<SalesCommandLog> SalesCommandLogs => Set<SalesCommandLog>();
    public DbSet<PaymentRequestRecord> PaymentRequestRecords => Set<PaymentRequestRecord>();
    public DbSet<PaymentRequestMember> PaymentRequestMembers => Set<PaymentRequestMember>();
    public DbSet<PaymentRequestRecordOrder> PaymentRequestRecordOrders => Set<PaymentRequestRecordOrder>();
    public DbSet<ShopperPushDevice> ShopperPushDevices => Set<ShopperPushDevice>();
    public DbSet<PaymentSubmissionAudit> PaymentSubmissionAudits => Set<PaymentSubmissionAudit>();
    public DbSet<ShopperRefreshToken> ShopperRefreshTokens => Set<ShopperRefreshToken>();
    public DbSet<ShopperSupportRequest> ShopperSupportRequests => Set<ShopperSupportRequest>();
    public DbSet<ShopperDeletionRequest> ShopperDeletionRequests => Set<ShopperDeletionRequest>();
    public DbSet<OrphanedMediaObject> OrphanedMediaObjects => Set<OrphanedMediaObject>();
    public DbSet<LicenseMediaPurgeTask> LicenseMediaPurgeTasks => Set<LicenseMediaPurgeTask>();
    public DbSet<CustomerBalance> CustomerBalances => Set<CustomerBalance>();
    public DbSet<CustomerBalanceTransaction> CustomerBalanceTransactions => Set<CustomerBalanceTransaction>();
    public DbSet<PersonBalanceBaseline> PersonBalanceBaselines => Set<PersonBalanceBaseline>();
    public DbSet<ShopperPasswordResetCode> ShopperPasswordResetCodes => Set<ShopperPasswordResetCode>();
    public DbSet<SmsCampaign> SmsCampaigns => Set<SmsCampaign>();
    public DbSet<SmsCampaignRecipient> SmsCampaignRecipients => Set<SmsCampaignRecipient>();
    public DbSet<WhatsAppAccount> WhatsAppAccounts => Set<WhatsAppAccount>();
    public DbSet<NetgsmAccount> NetgsmAccounts => Set<NetgsmAccount>();
    public DbSet<NetgsmDeparture> NetgsmDepartures => Set<NetgsmDeparture>();
    public DbSet<InstagramAccount> InstagramAccounts => Set<InstagramAccount>();
    public DbSet<WaConversation> WaConversations => Set<WaConversation>();
    public DbSet<WaMessage> WaMessages => Set<WaMessage>();
    public DbSet<WaSendAttempt> WaSendAttempts => Set<WaSendAttempt>();
    public DbSet<WaLabel> WaLabels => Set<WaLabel>();
    public DbSet<WaLabelRule> WaLabelRules => Set<WaLabelRule>();
    public DbSet<WaConversationLabel> WaConversationLabels => Set<WaConversationLabel>();
    public DbSet<WaDekontExtraction> WaDekontExtractions => Set<WaDekontExtraction>();
    public DbSet<WaMarketingPreference> WaMarketingPreferences => Set<WaMarketingPreference>();
    public DbSet<WaDroppedInbound> WaDroppedInbounds => Set<WaDroppedInbound>();
    public DbSet<Category> Categories => Set<Category>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<ProductVariant> ProductVariants => Set<ProductVariant>();
    public DbSet<ProductBroadcastCode> ProductBroadcastCodes => Set<ProductBroadcastCode>();
    public DbSet<ProductTargetBarcode> ProductTargetBarcodes => Set<ProductTargetBarcode>();
    public DbSet<ProductPhoto> ProductPhotos => Set<ProductPhoto>();
    public DbSet<StockMovement> StockMovements => Set<StockMovement>();
    public DbSet<OrderUndoReceipt> OrderUndoReceipts => Set<OrderUndoReceipt>();
    public DbSet<ReturnBatch> ReturnBatches => Set<ReturnBatch>();
    public DbSet<PendingExchange> PendingExchanges => Set<PendingExchange>();
    public DbSet<BarcodeCounter> BarcodeCounters => Set<BarcodeCounter>();
    public DbSet<IysConsent> IysConsents => Set<IysConsent>();
    public DbSet<IysConsentEvent> IysConsentEvents => Set<IysConsentEvent>();
    public DbSet<ObifinConnection> ObifinConnections => Set<ObifinConnection>();
    public DbSet<BankConnection> BankConnections => Set<BankConnection>();
    public DbSet<BankAccount> BankAccounts => Set<BankAccount>();
    public DbSet<BankTransaction> BankTransactions => Set<BankTransaction>();
    public DbSet<PaymentMatch> PaymentMatches => Set<PaymentMatch>();
    public DbSet<CustomerIbanMemory> CustomerIbanMemories => Set<CustomerIbanMemory>();
    public DbSet<PaymentMatchGap> PaymentMatchGaps => Set<PaymentMatchGap>();
    public DbSet<BankDecisionEvent> BankDecisionEvents => Set<BankDecisionEvent>();
    public DbSet<BankIbanState> BankIbanStates => Set<BankIbanState>();
    public DbSet<PaymentExpectationAllocation> PaymentExpectationAllocations => Set<PaymentExpectationAllocation>();
    public DbSet<PaymentShipmentStep> PaymentShipmentSteps => Set<PaymentShipmentStep>();
    public DbSet<PaymentShipmentStepOrder> PaymentShipmentStepOrders => Set<PaymentShipmentStepOrder>();
    public DbSet<DataDestructionRecord> DataDestructionRecords => Set<DataDestructionRecord>();
    public DbSet<BankSubjectRequest> BankSubjectRequests => Set<BankSubjectRequest>();
    public DbSet<ObifinCopyDeletion> ObifinCopyDeletions => Set<ObifinCopyDeletion>();
    public DbSet<BankFeedAlert> BankFeedAlerts => Set<BankFeedAlert>();

    /// <summary>
    /// Türetilmiş kolonların tazelendiği <b>tek</b> nokta.
    ///
    /// Neden controller'da değil burada: <c>Product.NameSearch</c> türetilmiş bir
    /// değer, girdisi <c>Name</c>. Girdi değiştiğinde yeniden hesaplanmazsa kolon
    /// bayatlar ve arama sessizce YANLIŞ sonuç döner — patlamaz, sadece yanlış
    /// cevap verir; bu da en geç fark edilen hata sınıfı. Controller'da elle
    /// atansaydı bugün var olmayan bir yazma yolu (içe aktarma, WPF senkronu,
    /// ileride bir toplu düzenleme ucu) kuralı sessizce atlardı. Buradan
    /// geçmeyen yazma yolu yok.
    /// </summary>
    private void SyncDerivedColumns()
    {
        foreach (var entry in ChangeTracker.Entries<Product>())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified)) continue;

            entry.Entity.NameSearch = SearchNormalizer.Normalize(entry.Entity.Name);
        }

        foreach (var entry in ChangeTracker.Entries<ProductBroadcastCode>())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified)) continue;
            entry.Entity.CodeNormalized = SearchNormalizer.Normalize(entry.Entity.Code);
        }

        foreach (var entry in ChangeTracker.Entries<ProductTargetBarcode>())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified)) continue;
            // Normalize(null) boş dize döndürüyor: satıcı ekseni olmayan hedef '' anahtarıyla NOT NULL kalıyor.
            entry.Entity.SellerAxisValueNorm = SearchNormalizer.Normalize(entry.Entity.SellerAxisValue);
        }

        foreach (var entry in ChangeTracker.Entries<ProductVariant>())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified)) continue;
            // Normalize(null) boş dize döndürüyor — eksensiz satır da NOT NULL kalıyor.
            entry.Entity.Axis1ValueNorm = SearchNormalizer.Normalize(entry.Entity.Axis1Value);
            entry.Entity.Axis2ValueNorm = SearchNormalizer.Normalize(entry.Entity.Axis2Value);
        }
    }

    /// <summary>
    /// <see cref="NetgsmAccount.UpdatedAt"/> bir eşzamanlılık jetonu; her
    /// güncellemede <b>kesin</b> ilerlemesi gerekiyor. Çağıranların
    /// <c>UtcNow</c> atamasına güvenemeyiz: atamayı unutan yol jetonu hiç
    /// ilerletmez, atayan yol da saat geri gittiyse/ilerlemediyse aynı değeri
    /// yazabilir. <c>max(UtcNow, özgün + 1 tick)</c> ikisini de kapatır — iki
    /// yazar aynı sonraki değeri üretse bile <c>WHERE UpdatedAt = özgün</c>
    /// nedeniyle yalnız biri kazanır.
    /// </summary>
    private void StampNetgsmAccountVersions() => StampVersions<NetgsmAccount>(a => a.UpdatedAt);

    /// <summary>
    /// <see cref="PaymentMatch.UpdatedAt"/> de jeton ve aynı gerekçeyle burada
    /// damgalanır: satırı eşleştirici, bağdaştırıcının üç yolu (bağ, elle eşleme,
    /// kaldırma), KVKK silmesi ve saklama işi yazar. Atamayı unutan gelecekteki
    /// bir yazan kayıp güncelleme korumasını sessizce kapatırdı. Yazanların kendi
    /// <c>UtcNow</c> atamaları zararsız kalır; damga onların üstüne yazar.
    /// </summary>
    private void StampPaymentMatchVersions() => StampVersions<PaymentMatch>(m => m.UpdatedAt);

    /// <summary>
    /// <see cref="CustomerBalance.UpdatedAt"/> (F02 jetonu) ortak bakiyenin kişi kilidinin de jetonudur (spec
    /// 2026-10-11 §4.11, M6): grup değişimi kancası ve birleştiricinin sıfır bakiye damgası satırı yalnız "değişti"
    /// işaretler, değeri burada ilerler. <c>UtcNow</c> atamasına güvenen bugünkü yazarlar saat geri giderse aynı
    /// değeri yazabilirdi; <c>max(UtcNow, özgün + 1 tick)</c> ile bir dokunuş hiçbir zaman kaybolmaz.
    /// </summary>
    private void StampCustomerBalanceVersions() => StampVersions<CustomerBalance>(b => b.UpdatedAt);

    /// <summary><see cref="BankIbanState.UpdatedAt"/> de jeton (spec 2026-10-10 §2.5): "Evet" ile "Hayır" aynı satırda
    /// yarışır. Gerekçe <see cref="StampPaymentMatchVersions"/> ile aynı.</summary>
    private void StampBankIbanStateVersions() => StampVersions<BankIbanState>(s => s.UpdatedAt);

    /// <summary>
    /// <typeparamref name="TEntity"/>'nin değişmiş (<see cref="EntityState.Modified"/>)
    /// her girdisinde sürüm sütununu <c>max(UtcNow, özgün + 1 tick)</c> yapar ve
    /// değişmiş işaretler. Eklenen satır kendi değeriyle yazılır; silinen satırın
    /// sürümü yalnız <c>WHERE</c>'de özgün değerle karşılaştırılır — ikisinde de
    /// damga yok.
    /// </summary>
    private void StampVersions<TEntity>(Expression<Func<TEntity, DateTimeOffset>> versionProperty)
        where TEntity : class
    {
        foreach (var entry in ChangeTracker.Entries<TEntity>())
        {
            if (entry.State != EntityState.Modified)
                continue;

            var version = entry.Property(versionProperty);
            var original = version.OriginalValue;
            var now = DateTimeOffset.UtcNow;

            version.CurrentValue = now > original
                ? now
                : original.AddTicks(1);

            version.IsModified = true;
        }
    }

    // DİKKAT — parametresiz SaveChanges() ve SaveChangesAsync(ct) aşırı yüklemeleri
    // BİLEREK override edilmedi: EF'te ikisi de burada override edilen
    // (bool acceptAllChangesOnSuccess, …) sürümüne yönleniyor. Yani asıl zincir
    // bu ikisi; dördünü birden override etmek aynı işi iki kez yaptırırdı.
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        SyncDerivedColumns();
        // Ortak bakiye §4.11 kancası; sync: true iken görev tamamlanmış döner (bkz. PersonGroupSaveHook).
        PersonGroupSaveHook.RunAsync(this, sync: true, CancellationToken.None).GetAwaiter().GetResult();
        StampNetgsmAccountVersions();
        StampPaymentMatchVersions();
        StampCustomerBalanceVersions();
        StampBankIbanStateVersions();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override async Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        SyncDerivedColumns();
        await PersonGroupSaveHook.RunAsync(this, sync: false, cancellationToken);
        StampNetgsmAccountVersions();
        StampPaymentMatchVersions();
        StampCustomerBalanceVersions();
        StampBankIbanStateVersions();
        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>
    /// Değişiklik akışı imleci <c>ChangeSeq</c>'in TEK eşlemesi (müşteri
    /// projeksiyonu, yayın, sipariş, kargo dosyası). rowversion: değer üreteci
    /// SQL Server, her yazımda ilerler. NumberToBytesConverter büyük-endian:
    /// ikili karşılaştırma sayısal sırayla aynı, bu yüzden LINQ'taki &gt; / &lt;
    /// doğru çevrilir. Eşzamanlılık jetonu DEĞİL — bugünkü yazıcıların
    /// davranışı değişmesin; jetonu olan tablo kendi jetonunu ayrıca tanımlar.
    /// Göçte DEFAULT verilmez: rowversion kolonunda DEFAULT yasak, motor var
    /// olan satırları kendisi doldurur.
    /// </summary>
    private static void ConfigureChangeSeq(PropertyBuilder<long> property) =>
        property
            .HasColumnType("rowversion")
            .HasConversion<byte[]>()
            .ValueGeneratedOnAddOrUpdate();

    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<Customer>(b =>
        {
            b.HasKey(c => c.Id);
            b.Property(c => c.Email).HasMaxLength(256).IsRequired();
            b.HasIndex(c => c.Email).IsUnique();
            b.Property(c => c.Name).HasMaxLength(200).IsRequired();
            b.Property(c => c.PasswordHash).HasMaxLength(256).IsRequired();
            // R12-S01: nesil, Customer satırının eşzamanlılık jetonu. Yazı
            // "WHERE ... AND AuthVersion = <okunan>" ile gider; araya giren bir
            // kimlik geçersizleştirmesi olduysa bayat yazı satırı bulamaz ve
            // DbUpdateConcurrencyException'a düşer. Böylece iki değişim aynı
            // nesli okuyup aynı sonraki değeri yazamaz.
            b.Property(c => c.AuthVersion).IsConcurrencyToken();
        });

        mb.Entity<AdminUser>(b =>
        {
            b.HasKey(a => a.Id);
            b.Property(a => a.Username).HasMaxLength(64).IsRequired();
            b.HasIndex(a => a.Username).IsUnique();
            b.Property(a => a.PasswordHash).HasMaxLength(256).IsRequired();
        });

        mb.Entity<Sku>(b =>
        {
            b.HasKey(s => s.Code);
            b.Property(s => s.Code).HasMaxLength(16);
            b.Property(s => s.DisplayName).HasMaxLength(80).IsRequired();
            b.Property(s => s.Description).HasMaxLength(500);
        });

        mb.Entity<License>(b =>
        {
            b.HasKey(l => l.Id);
            b.Property(l => l.LicenseKey).HasMaxLength(40).IsRequired();
            b.HasIndex(l => l.LicenseKey).IsUnique();
            b.HasOne(l => l.Customer).WithMany(c => c.Licenses)
                .HasForeignKey(l => l.CustomerId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne(l => l.Sku).WithMany()
                .HasForeignKey(l => l.SkuCode).OnDelete(DeleteBehavior.Restrict);
            b.Property(l => l.RevokeReason).HasMaxLength(500);
            b.Property(l => l.ShopperCode).HasMaxLength(20);
            b.HasIndex(l => l.ShopperCode).IsUnique();
            b.Property(l => l.PaymentIban).HasMaxLength(34);
            b.Property(l => l.PaymentAccountHolder).HasMaxLength(200);
        });

        mb.Entity<Activation>(b =>
        {
            b.HasKey(a => a.Id);
            b.Property(a => a.HardwareFingerprint).HasMaxLength(128).IsRequired();
            b.Property(a => a.MachineName).HasMaxLength(128);
            b.HasOne(a => a.License).WithMany(l => l.Activations)
                .HasForeignKey(a => a.LicenseId).OnDelete(DeleteBehavior.Cascade);
            // Filtered unique index — only enforce uniqueness for active rows
            b.HasIndex(a => new { a.LicenseId, a.HardwareFingerprint })
                .HasFilter("[DeactivatedAt] IS NULL")
                .IsUnique();
        });

        mb.Entity<EmailConfirmationToken>(b =>
        {
            b.HasKey(t => t.Token);
            b.HasOne(t => t.Customer).WithMany()
                .HasForeignKey(t => t.CustomerId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(t => new { t.CustomerId, t.UsedAt });
        });

        mb.Entity<AuditLogEntry>(b =>
        {
            b.HasKey(a => a.Id);
            b.Property(a => a.AdminUsername).HasMaxLength(AuditLogEntry.AdminUsernameMaxLength).IsRequired();
            b.Property(a => a.EventType).HasMaxLength(64).IsRequired();
            b.Property(a => a.TargetType).HasMaxLength(32).IsRequired();
            b.Property(a => a.TargetId).HasMaxLength(64);
            b.Property(a => a.Details).HasMaxLength(4000);
            b.Property(a => a.IpAddress).HasMaxLength(64);
            b.HasIndex(a => a.OccurredAt);
            b.HasIndex(a => new { a.AdminId, a.OccurredAt });
            b.HasIndex(a => new { a.TargetType, a.TargetId });
        });

        mb.Entity<EmailLog>(b =>
        {
            b.HasKey(e => e.Id);
            b.Property(e => e.TemplateKey).HasMaxLength(64).IsRequired();
            b.Property(e => e.ContextKey).HasMaxLength(64);
            b.Property(e => e.Error).HasMaxLength(2000);
            b.HasIndex(e => new { e.CustomerId, e.TemplateKey, e.ContextKey });
            b.HasIndex(e => e.SentAt);
        });

        mb.Entity<PasswordResetToken>(b =>
        {
            b.HasKey(t => t.Id);
            b.HasOne(t => t.Customer).WithMany()
                .HasForeignKey(t => t.CustomerId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(t => new { t.CustomerId, t.UsedAt });
            // "Kullanıldı mı" kontrolü ile damgalama arasındaki pencereyi kapatır:
            // aynı sıfırlama bağlantısı iki kez POST edildiğinde ikisi de UsedAt'i
            // null görüp ikisi de parolayı değiştirebiliyordu. Jeton UPDATE'e
            // WHERE UsedAt IS NULL ekliyor; ikinci istek jeton hatası alır ve
            // token-invalid döner.
            b.Property(t => t.UsedAt).IsConcurrencyToken();
        });

        mb.Entity<IntakeFormConfig>(b =>
        {
            b.HasKey(c => c.Id);
            b.HasOne(c => c.Customer).WithOne()
                .HasForeignKey<IntakeFormConfig>(c => c.CustomerId)
                .OnDelete(DeleteBehavior.Cascade);
            b.Property(c => c.Slug).HasMaxLength(32).IsRequired();
            b.HasIndex(c => c.Slug).IsUnique();
            b.Property(c => c.WhatsAppPhone).HasMaxLength(20).IsRequired();
            b.Property(c => c.CustomTitle).HasMaxLength(100);
        });

        mb.Entity<IntakeFormSubmission>(b =>
        {
            b.HasKey(s => s.Id);
            b.HasOne(s => s.Config).WithMany()
                .HasForeignKey(s => s.IntakeFormConfigId)
                .OnDelete(DeleteBehavior.Cascade);
            b.Property(s => s.Username).HasMaxLength(64).IsRequired();
            b.Property(s => s.YouTubeUsername).HasMaxLength(64);
            b.Property(s => s.InstagramUsername).HasMaxLength(64);
            b.Property(s => s.FacebookUsername).HasMaxLength(64);
            b.Property(s => s.TikTokUsername).HasMaxLength(64);
            b.Property(s => s.YouTubeChannelId).HasMaxLength(48);
            b.Property(s => s.FullName).HasMaxLength(200).IsRequired();
            b.Property(s => s.Address).HasMaxLength(500).IsRequired();
            b.Property(s => s.City).HasMaxLength(50);
            b.Property(s => s.District).HasMaxLength(50);
            b.Property(s => s.Phone).HasMaxLength(20);
            b.Property(s => s.Email).HasMaxLength(200);
            b.Property(s => s.TcknProtected).HasColumnName("Tckn").HasMaxLength(Services.Privacy.TcknProtector.ProtectedMaxLength);
            b.Property(s => s.IpAddress).HasMaxLength(64);
            b.Property(s => s.UserAgent).HasMaxLength(500);
            b.Property(s => s.KvkkTextVersion).HasMaxLength(32);
            // Şirket adına fatura (spec 2026-12-23 §7): sekiz nullable kolon; vergi no TCKN gibi şifreli.
            b.Property(s => s.InvoiceTitle).HasMaxLength(200);
            b.Property(s => s.InvoiceTaxNumberProtected).HasMaxLength(Services.Privacy.TcknProtector.ProtectedMaxLength);
            b.Property(s => s.InvoiceTaxOffice).HasMaxLength(100);
            b.Property(s => s.InvoiceCity).HasMaxLength(50);
            b.Property(s => s.InvoiceDistrict).HasMaxLength(50);
            b.Property(s => s.InvoiceAddress).HasMaxLength(500);
            b.HasIndex(s => new { s.IntakeFormConfigId, s.SubmittedAt });
        });

        mb.Entity<CustomerBackup>(e =>
        {
            e.HasKey(b => b.Id);
            e.Property(b => b.BlobPath).HasMaxLength(500).IsRequired();
            e.Property(b => b.ChecksumSha256).HasMaxLength(64).IsRequired();
            e.Property(b => b.UserAgent).HasMaxLength(200);
            e.Property(b => b.MachineName).HasMaxLength(100);
            e.HasOne(b => b.Customer)
                .WithMany()
                .HasForeignKey(b => b.CustomerId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(b => new { b.CustomerId, b.CreatedAt })
                .IsDescending(false, true)
                .HasDatabaseName("IX_CustomerBackups_CustomerId_CreatedAt_DESC");
        });

        mb.Entity<BackupQuotaCounter>(e =>
        {
            e.HasKey(c => c.CustomerId);
            // CustomerId çağıranın verdiği doğal anahtar — EF convention'ı Guid
            // PK'yi ValueGeneratedOnAdd sayıyor, kasıtlı kapatıyoruz.
            e.Property(c => c.CustomerId).ValueGeneratedNever();
            e.Property(c => c.RowVersion).IsRowVersion();
            e.HasOne(c => c.Customer)
                .WithMany()
                .HasForeignKey(c => c.CustomerId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        mb.Entity<RefreshToken>(b =>
        {
            b.HasKey(t => t.Id);
            b.Property(t => t.TokenHash).HasMaxLength(64).IsRequired();
            b.Property(t => t.ReplacedByTokenHash).HasMaxLength(64);
            b.Property(t => t.CreatedByIp).HasMaxLength(64);
            b.HasOne(t => t.Customer).WithMany()
                .HasForeignKey(t => t.CustomerId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(t => t.TokenHash).IsUnique();
            b.HasIndex(t => new { t.CustomerId, t.RevokedAt });
            // Rotasyonun tek kullanımlık olması buna bağlı: eşzamanlılık
            // belirteci sayesinde EF, iptali "UPDATE ... WHERE RevokedAt IS NULL"
            // olarak yazar. Belirteç olmasaydı iki eşzamanlı yenileme aynı
            // satırı okuyup ikisi de geçerli token üretirdi — çalınan token
            // meşru olanla yan yana yaşardı, yani tek kullanımlık rotasyonun
            // tek varlık sebebi (hırsızlığı yakalamak) ortadan kalkardı.
            // Bilerek rowversion DEĞİL: rowversion SQL Server'a özgü, bu ise
            // Postgres'te de aynı çalışır ve şema değişikliği istemez.
            b.Property(t => t.RevokedAt).IsConcurrencyToken();
        });

        mb.Entity<PushDevice>(b =>
        {
            b.HasKey(d => d.Id);
            b.Property(d => d.DeviceId).HasMaxLength(64).IsRequired();
            b.Property(d => d.Platform).HasMaxLength(16).IsRequired();
            b.Property(d => d.PushToken).HasMaxLength(512).IsRequired();
            b.HasOne(d => d.Customer).WithMany()
                .HasForeignKey(d => d.CustomerId).OnDelete(DeleteBehavior.Cascade);
            // Same customer + device → upsert (no duplicate per device).
            b.HasIndex(d => new { d.CustomerId, d.DeviceId }).IsUnique();
            b.HasIndex(d => d.PushToken);
            // Y18: bağ yalnız doğrulanmış oturumdan yazılır. Pasif satırda üçü de boş; sahipte eleman yok, elemanda var.
            b.ToTable(t => t.HasCheckConstraint(PushDevice.PrincipalCheck,
                "([RegisteredAsOwner] IS NULL AND [OperatorId] IS NULL AND [BindingId] IS NULL)"
                + " OR ([RegisteredAsOwner] IS NOT NULL AND [RegisteredAsOwner] = 1 AND [OperatorId] IS NULL)"
                + " OR ([RegisteredAsOwner] IS NOT NULL AND [RegisteredAsOwner] = 0 AND [OperatorId] IS NOT NULL)"));
            // Bir teslim adresi tek etkin alıcıya bağlıdır: ortak cihazda önceki hesabın bağı yenisiyle birlikte
            // kalamaz. Eşzamanlı iki kayıt da bu indekste ayrışır. Pasif (eski) satırlar filtre dışıdır.
            b.HasIndex(d => d.PushToken, PushDevice.BoundTokenIndex)
                .IsUnique()
                .HasFilter("[RegisteredAsOwner] IS NOT NULL");
        });

        mb.Entity<Payment>(b =>
        {
            b.HasKey(p => p.Id);
            b.Property(p => p.PayerName).HasMaxLength(200).IsRequired();
            b.Property(p => p.Amount).HasPrecision(18, 2);
            b.Property(p => p.ReferansNo).HasMaxLength(64).IsRequired();
            b.Property(p => p.PdfHash).HasMaxLength(64);
            b.HasIndex(p => p.PdfHash).IsUnique();
            b.Property(p => p.RejectReason).HasMaxLength(500);
            // Status eşzamanlılık jetonu (2026-09-09 denetimi F04): Pending →
            // Approved/Rejected geçişi TEK kazananlı olmalı. Jeton olmadan iki
            // paralel karar read-check-write ile birbirini ezebiliyordu (gerçek
            // SQL Server'da tekrar üretildi). UPDATE artık "WHERE Status =
            // okunan değer" içerir; kaybeden DbUpdateConcurrencyException alır
            // ve controller 409 döner.
            b.Property(p => p.Status).HasConversion<int>().IsConcurrencyToken();
            b.Property(p => p.ShipmentDirective).HasConversion<int>();
            b.HasOne(p => p.License).WithMany()
                .HasForeignKey(p => p.LicenseId).OnDelete(DeleteBehavior.Cascade);
            // Duplicate dekont protection: same license + same referansNo → reject.
            b.HasIndex(p => new { p.LicenseId, p.ReferansNo }).IsUnique();
            // Common query: list pending by license, newest first.
            b.HasIndex(p => new { p.LicenseId, p.Status, p.CreatedAt });
            // Kargo PR E: mobile Panel "Bekleyen kargolar" / "Alıcı ödemeli" tab filtreleri.
            b.HasIndex(p => new { p.LicenseId, p.ShipmentDirective, p.Status });
            // Shopper upload alanları — Faz 0a, 2026-05-20.
            b.Property(p => p.MediaObjectKey).HasMaxLength(256);
            b.Property(p => p.MediaContentType).HasMaxLength(128);
            b.Property(p => p.MetadataHash).HasMaxLength(64);
            b.HasIndex(p => p.MetadataHash);
            b.Property(p => p.RecipientIban).HasMaxLength(34);
            b.Property(p => p.RecipientName).HasMaxLength(200);
            b.Property(p => p.FraudFlags).HasMaxLength(256).IsRequired();
            b.Property(p => p.ParserConfidence).HasMaxLength(16).IsRequired();
            b.HasIndex(p => p.ShopperId);
            // Banka havalesi onayı (spec 2026-10-10 §2.3). DEFAULT yalnız sütunu bilmeyen (geri alınan) imajın INSERT'i
            // için; ValueGeneratedNever olmasa EF 0. değerde sütunu INSERT'ten çıkarır, OUTPUT ile geri okurdu.
            b.Property(p => p.Source).HasConversion<string>().HasMaxLength(16)
                .HasDefaultValue(PaymentSource.Receipt).ValueGeneratedNever().IsRequired();
            b.Property(p => p.ApprovalSource).HasConversion<string>().HasMaxLength(16);
            b.HasIndex(p => new { p.LicenseId, p.WpfCustomerId }).HasFilter("[WpfCustomerId] IS NOT NULL");
            // Tekil DEĞİL: geri alınan onayın Rejected satırı aynı hareketi taşır, yeniden onay yeni satır yazar.
            b.HasIndex(p => new { p.LicenseId, p.BankTransactionId }).HasFilter("[BankTransactionId] IS NOT NULL");
        });

        // Siparişler (PR siparis-sync 2026-05-13): WPF lokal StreamSession + Label'ların
        // server replikası, mobile Panel Siparişler ekranı için.
        mb.Entity<StreamSession>(b =>
        {
            b.HasKey(s => s.Id);
            b.Property(s => s.Title).HasMaxLength(200);
            b.Property(s => s.Platforms).HasMaxLength(200);
            b.Property(s => s.Notes).HasMaxLength(2000);
            b.HasOne(s => s.License).WithMany()
                .HasForeignKey(s => s.LicenseId).OnDelete(DeleteBehavior.Cascade);
            // Mobile "yayın listesi" en yeni başta.
            b.HasIndex(s => new { s.LicenseId, s.StartedAt });
            b.HasIndex(s => new { s.LicenseId, s.UpdatedAt }); // reverse-sync cursor
            // Sahiplik ve devir (yayın ve etiket senkronu, spec 2026-10-13 §2, §3.1).
            b.Property(s => s.OwnerMachineName).HasMaxLength(128);
            b.Property(s => s.ForceEndedBy).HasMaxLength(64);
            ConfigureChangeSeq(b.Property(s => s.ChangeSeq));
            b.HasIndex(s => new { s.LicenseId, s.ChangeSeq });
            // Canlı ve devrediliyor yayınlar (§4.5): devredilmemiş satırlar
            // lisansın yayınlarının küçük bir kısmı. Ad açık, çünkü filtreli tek
            // kolonlu bir "IX_..._LicenseId" genel bir indeks sanılırdı.
            b.HasIndex(s => s.LicenseId)
                .HasFilter("[ReleasedAt] IS NULL")
                .HasDatabaseName("IX_StreamSessions_LicenseId_Unreleased");
            // Yayın dışı satış (plan 2026-12-18 D02): lisans ve İstanbul günü başına en çok bir günlük oturum.
            // Yayınlarda gün boş; süzgeç onları tekillikten dışlar.
            b.HasIndex(s => new { s.LicenseId, s.OffBroadcastDay })
                .IsUnique()
                .HasFilter("[OffBroadcastDay] IS NOT NULL");
        });

        mb.Entity<Order>(b =>
        {
            b.HasKey(o => o.Id);
            b.Property(o => o.CustomerId).HasMaxLength(64).IsRequired();
            b.Property(o => o.Platform).HasMaxLength(32).IsRequired();
            b.Property(o => o.Username).HasMaxLength(200).IsRequired();
            b.Property(o => o.DisplayName).HasMaxLength(200);
            b.Property(o => o.MessageText).HasMaxLength(2000).IsRequired();
            b.Property(o => o.Code).HasMaxLength(64);
            b.Property(o => o.Price).HasPrecision(18, 2);
            b.Property(o => o.CancelReason).HasMaxLength(500);
            // Bkz. Order.SyncVersion: siparişi kilitler, asıl korunan ondan
            // türetilen stok defteri. Jeton olmadan paralel iki senkron isteği
            // aynı hareket toplamını okuyup aynı telafiyi iki kez yazıyordu.
            b.Property(o => o.SyncVersion).IsConcurrencyToken();
            b.HasOne(o => o.License).WithMany()
                .HasForeignKey(o => o.LicenseId).OnDelete(DeleteBehavior.Cascade);
            // 2026-05-15 fix: SQL Server iki cascade path (Order→License + Order→
            // Session→License) için "may cause cycles" verir. NoAction'a alındı;
            // StreamSession silinmediği sürece davranış aynı.
            b.HasOne(o => o.Session).WithMany()
                .HasForeignKey(o => o.SessionId).OnDelete(DeleteBehavior.NoAction);
            // "Belirli yayının siparişleri" sorgusu için.
            b.HasIndex(o => new { o.LicenseId, o.SessionId, o.AddedAt });
            // "Müşterinin tüm siparişleri" sorgusu için.
            b.HasIndex(o => new { o.LicenseId, o.CustomerId });
            // Reverse-sync cursor.
            b.HasIndex(o => new { o.LicenseId, o.UpdatedAt });
            // Ürün silinmeden önce "bu ürüne bağlı sipariş var mı" sorusu ve
            // panel ürün-bazlı sipariş listesi bu indeksi okur. FK yok, indeks var.
            b.HasIndex(o => new { o.LicenseId, o.ProductId });
            // Yayın ve etiket senkronu (spec 2026-10-13 §3.1). ParentOrderId ve
            // ShipmentId FK DEĞİL — ProductId ile aynı gerekçe (Order.ProductId).
            b.Property(o => o.PrintBatchId).HasMaxLength(40);
            b.Property(o => o.PaidPrice).HasPrecision(18, 2);
            ConfigureChangeSeq(b.Property(o => o.ChangeSeq));
            b.HasIndex(o => new { o.LicenseId, o.ChangeSeq });
            // Dosya türetmesi (DM7): bağlı siparişler; bağsızlar indekste yok.
            b.HasIndex(o => new { o.LicenseId, o.ShipmentId })
                .HasFilter("[ShipmentId] IS NOT NULL");
            // İade ve iptalde stok (iade planı 2026-12-16 G10). Yeni alanlar boş bırakılabilir, göç doldurmaz.
            b.Property(o => o.ReturnEligibleAmount).HasPrecision(18, 2);
            // Tek iade: paket bağı SyncVersion ile birlikte jeton. Paket kaydı siparişi "aynı lisans, boş bağ, okunan
            // sürüm" koşuluyla günceller; iki paket aynı satırı yazamaz.
            b.Property(o => o.ReturnBatchId).IsConcurrencyToken();
            // Paket bağı lisans sınırını taşır: (LicenseId, ReturnBatchId) yalnız aynı lisansın paketine gider. Sipariş
            // ve paket lisansla kaskadla gider; aralarındaki bağ NoAction (ikinci kaskad yolu olmasın).
            b.HasOne<ReturnBatch>().WithMany()
                .HasForeignKey(o => new { o.LicenseId, o.ReturnBatchId })
                .OnDelete(DeleteBehavior.NoAction);
            // Paketin satırları; iade edilmemiş siparişler indekste yok.
            b.HasIndex(o => new { o.LicenseId, o.ReturnBatchId })
                .HasFilter("[ReturnBatchId] IS NOT NULL");
            // Değişim notunun kaynak bağı lisans sınırını taşısın diye (bkz. PendingExchange): (LicenseId, Id) tekil.
            b.HasAlternateKey(o => new { o.LicenseId, o.Id });
        });

        mb.Entity<OrderUndoReceipt>(b =>
        {
            b.HasKey(r => new { r.LicenseId, r.OrderId, r.ReplicaId, r.OperationId });
            b.HasOne<Order>().WithMany()
                .HasForeignKey(r => new { r.LicenseId, r.OrderId })
                .HasPrincipalKey(o => new { o.LicenseId, o.Id })
                .OnDelete(DeleteBehavior.Cascade);
        });

        // WhatsApp template sync (PR 2026-05-15): WPF PaymentSettings replikası.
        mb.Entity<WhatsAppTemplateSettings>(b =>
        {
            b.HasKey(s => s.Id);
            b.Property(s => s.PaymentTemplate).HasMaxLength(2000).IsRequired();
            b.Property(s => s.ShippingWonTemplate).HasMaxLength(2000).IsRequired();
            b.HasOne(s => s.License).WithMany()
                .HasForeignKey(s => s.LicenseId).OnDelete(DeleteBehavior.Cascade);
            // License başına en fazla bir satır.
            b.HasIndex(s => s.LicenseId).IsUnique();
        });

        mb.Entity<BroadcastPost>(b =>
        {
            b.HasKey(p => p.Id);
            b.Property(p => p.Type).HasConversion<int>();
            b.Property(p => p.TextBody).HasMaxLength(2000);
            b.Property(p => p.MediaObjectKey).HasMaxLength(512);
            b.Property(p => p.MediaContentType).HasMaxLength(64);
            b.HasOne(p => p.License).WithMany()
                .HasForeignKey(p => p.LicenseId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(p => new { p.LicenseId, p.CreatedAt })
                .IsDescending(false, true);
            b.HasIndex(p => new { p.ExpiresAt, p.IsPinned });
        });

        // Multi-operator PR-5 (2026-05-14): yayıncı ekibinin ek üyeleri.
        mb.Entity<OperatorUser>(b =>
        {
            b.HasKey(o => o.Id);
            b.Property(o => o.Email).HasMaxLength(256).IsRequired();
            b.Property(o => o.Name).HasMaxLength(200).IsRequired();
            b.Property(o => o.PasswordHash).HasMaxLength(256).IsRequired();
            b.Property(o => o.Role).HasMaxLength(16).IsRequired();
            // Varsayılan değer yok: eski imajın eklediği satır null kalır ve erişim vermez.
            b.ToTable(t => t.HasCheckConstraint("CK_OperatorUsers_SectionMask",
                "[SectionMask] IS NULL OR ([SectionMask] >= 0 AND [SectionMask] <= 511)"));
            b.HasOne(o => o.License).WithMany()
                .HasForeignKey(o => o.LicenseId).OnDelete(DeleteBehavior.Cascade);
            // Aynı License altında aynı email'den ikinci kayıt olmasın.
            b.HasIndex(o => new { o.LicenseId, o.Email }).IsUnique();
        });

        mb.Entity<OperatorRefreshSession>(b =>
        {
            b.HasKey(s => s.Id);
            // Lisans ve müşteri, giriş anındaki bağı korur. Silme yalnız operatörden yayılır.
            b.HasOne<OperatorUser>().WithMany()
                .HasForeignKey(s => s.OperatorId).OnDelete(DeleteBehavior.Cascade);
        });

        mb.Entity<OperatorRefreshToken>(b =>
        {
            b.HasKey(t => t.TokenHash);
            b.Property(t => t.TokenHash).HasMaxLength(64);
            b.HasOne(t => t.Session).WithMany()
                .HasForeignKey(t => t.SessionId).OnDelete(DeleteBehavior.Cascade);
        });

        // Kümülatif kargo PR-D (2026-05-13): WPF lokal Shipment'ların server replikası.
        mb.Entity<Shipment>(b =>
        {
            b.HasKey(s => s.Id);
            b.Property(s => s.CustomerId).HasMaxLength(64).IsRequired();
            b.Property(s => s.CumulativeAmount).HasPrecision(18, 2);
            b.Property(s => s.Status).HasConversion<int>();
            b.HasOne(s => s.License).WithMany()
                .HasForeignKey(s => s.LicenseId).OnDelete(DeleteBehavior.Cascade);
            // Mobile Panel "Bekleyen kargolar" / "Alıcı ödemeli" tab filtreleri.
            b.HasIndex(s => new { s.LicenseId, s.Status, s.CreatedAt });
            // Customer detay query (müşterinin tüm kargo dosyaları).
            b.HasIndex(s => new { s.LicenseId, s.CustomerId });
            // Reverse sync cursor.
            b.HasIndex(s => new { s.LicenseId, s.UpdatedAt });
            // Yayın ve etiket senkronu (spec 2026-10-13 §3.1). Version
            // eşzamanlılık jetonu: sunucunun her dosya yazımı (shipments/sync,
            // K7 türetmesi) onu artırır, aynı dosyaya eşzamanlı ikinci yazım
            // DbUpdateConcurrencyException alır ve uç 409 döner. Jeton yalnız
            // modelde; kolon değişmez (NOT NULL, göçte DEFAULT 0 — S1 öncesi
            // imajın INSERT'i ona düşer, o imaj sürümü artırmaz ama jetonu da
            // okumaz).
            b.Property(s => s.Version).IsConcurrencyToken();
            ConfigureChangeSeq(b.Property(s => s.ChangeSeq));
            b.HasIndex(s => new { s.LicenseId, s.ChangeSeq });
        });

        // Kopya izi (yayın ve etiket senkronu, spec 2026-10-13 §3.1). Anahtar
        // lisans başına; lisans silinince izi de gider.
        mb.Entity<WpfReplica>(b =>
        {
            b.HasKey(r => new { r.LicenseId, r.ReplicaId });
            b.HasOne(r => r.License).WithMany()
                .HasForeignKey(r => r.LicenseId).OnDelete(DeleteBehavior.Cascade);
            b.Property(r => r.MachineName).HasMaxLength(128);
            b.Property(r => r.HardwareFingerprint).HasMaxLength(128);
            b.Property(r => r.ClientVersion).HasMaxLength(32);
            b.Property(r => r.BackfillDivergedLocal).HasDefaultValue(0);
            b.Property(r => r.BackfillDivergedServer).HasDefaultValue(0);
            b.Property(r => r.ReportedThreshold).HasPrecision(18, 2);
            b.Property(r => r.ReportedFee).HasPrecision(18, 2);
            // Sahip sessizliği ve "son 14 günde görülen kopyalar" (§4.6, §4.10).
            b.HasIndex(r => new { r.LicenseId, r.LastSeenAt });
        });

        // Protokolsüz satış isteği izi (§4.0): lisans başına tek satır, Licenses'ın
        // RowVersion'ına dokunmamak için ayrı tabloda (SalesLegacyTrace).
        mb.Entity<SalesLegacyTrace>(b =>
        {
            b.HasKey(t => t.LicenseId);
            b.HasOne(t => t.License).WithOne()
                .HasForeignKey<SalesLegacyTrace>(t => t.LicenseId).OnDelete(DeleteBehavior.Cascade);
        });

        // Lisans geneli kargo ayarı (yayın ve etiket senkronu S2, spec 2026-10-13
        // §3.1, §4.8; sahip kararı Y4). Lisans başına tek satır; lisans silinince
        // ayar da gider — cascade, çünkü lisansı silen bugünkü yol
        // (AdminCustomersController) ve S2 öncesi imaj bu tabloyu bilmez. Version
        // eşzamanlılık jetonu: aynı sürümü bekleyen eşzamanlı iki yazımdan biri
        // DbUpdateConcurrencyException alır (uç 409 stale).
        mb.Entity<LicenseShippingSettings>(b =>
        {
            b.HasKey(s => s.LicenseId);
            b.HasOne(s => s.License).WithOne()
                .HasForeignKey<LicenseShippingSettings>(s => s.LicenseId).OnDelete(DeleteBehavior.Cascade);
            b.Property(s => s.FreeShippingThreshold).HasPrecision(18, 2);
            b.Property(s => s.ShippingFee).HasPrecision(18, 2);
            b.Property(s => s.Version).IsConcurrencyToken();
            b.Property(s => s.UpdatedBy).HasMaxLength(64);
        });

        // Yayıncının veri sorumlusu bilgileri (KVKK K-3): müşteri başına bir satır, müşteri silinirse gider. Version
        // eşzamanlılık jetonu: aynı sürümü okuyan iki yazımdan ikincisi çakışır, yeniden okuyup dener
        // (Services.Privacy.DataControllerProfiles.UpsertAsync). Sınırların adı tam yazılır: bu sınıfın DbSet'i aynı adı taşır.
        mb.Entity<DataControllerProfile>(b =>
        {
            b.HasKey(p => p.CustomerId);
            b.HasOne(p => p.Customer).WithOne().HasForeignKey<DataControllerProfile>(p => p.CustomerId).OnDelete(DeleteBehavior.Cascade);
            b.Property(p => p.LegalName).HasMaxLength(Services.Privacy.DataControllerProfiles.LegalNameMax).IsRequired();
            b.Property(p => p.PostalAddress).HasMaxLength(Services.Privacy.DataControllerProfiles.PostalAddressMax).IsRequired();
            b.Property(p => p.KvkkEmail).HasMaxLength(Services.Privacy.DataControllerProfiles.EmailMax).IsRequired();
            b.Property(p => p.KepAddress).HasMaxLength(Services.Privacy.DataControllerProfiles.EmailMax);
            b.Property(p => p.Version).IsConcurrencyToken();
            b.Property(p => p.UpdatedBy).HasMaxLength(300).IsRequired();
        });

        // Veri sorumlusu bilgisinin sürümleri (KVKK m. 10/1-a ispatı, karar 24): yalnız eklenir; müşteri silinirse gider (purge
        // ayrıca siler, satır anonimleşir ama kalır). (Müşteri, sürüm) tekil: bir sürüm numarası tek içeriğe verilir.
        mb.Entity<DataControllerProfileVersion>(b =>
        {
            b.HasKey(v => v.Id);
            b.HasOne<Customer>().WithMany().HasForeignKey(v => v.CustomerId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(v => new { v.CustomerId, v.Version }).IsUnique();
            b.Property(v => v.LegalName).HasMaxLength(Services.Privacy.DataControllerProfiles.LegalNameMax).IsRequired();
            b.Property(v => v.PostalAddress).HasMaxLength(Services.Privacy.DataControllerProfiles.PostalAddressMax).IsRequired();
            b.Property(v => v.KvkkEmail).HasMaxLength(Services.Privacy.DataControllerProfiles.EmailMax).IsRequired();
            b.Property(v => v.KepAddress).HasMaxLength(Services.Privacy.DataControllerProfiles.EmailMax);
            b.Property(v => v.CreatedBy).HasMaxLength(300).IsRequired();
        });

        // Satış komutu günlüğü (yayın ve etiket senkronu S2, spec 2026-10-13 §3.1,
        // §4.6): idempotency ve denetim izi. Birincil anahtar istemcinin CommandId'si
        // — lisans sınırı yok, aynı Id başka lisansta görülürse content-conflict.
        // Lisans silinince günlük de gider: cascade, WpfReplicas ile aynı gerekçe
        // (lisansı silen bugünkü yol ve S2 öncesi imaj bu tabloyu bilmez). İndeks
        // lisansın denetim sorgusu ve saklama süresi için (LicenseId, CreatedAt).
        mb.Entity<SalesCommandLog>(b =>
        {
            b.HasKey(c => c.CommandId);
            b.Property(c => c.CommandId).ValueGeneratedNever();
            b.HasOne(c => c.License).WithMany()
                .HasForeignKey(c => c.LicenseId).OnDelete(DeleteBehavior.Cascade);
            b.Property(c => c.Kind).HasMaxLength(SalesCommandLog.KindMaxLength).IsRequired();
            b.Property(c => c.RequestHash).HasMaxLength(SalesCommandLog.RequestHashLength).IsFixedLength().IsRequired();
            b.Property(c => c.Status).HasMaxLength(SalesCommandLog.StatusMaxLength).IsRequired();
            b.Property(c => c.ResultJson).IsRequired();
            b.HasIndex(c => new { c.LicenseId, c.CreatedAt });
        });

        // Ödeme isteği kira ve teslim kaydı (yayın ve etiket senkronu S3, spec
        // 2026-10-13 §3.1, §6.4). Birincil anahtar istemcinin recordId'si. Lisans
        // silinince kayıt gider (cascade; lisansı silen bugünkü yol ve S3 öncesi
        // imaj bu tabloyu bilmez), üye ve sipariş satırları da kayıt üzerinden.
        // Alt tablolardan Licenses'a FK YOK: SQL Server aynı tabloya iki cascade
        // yolunu reddeder. Orders'a da yok: geri doldurulan geçmiş kaydın
        // siparişi sunucuda olmayabilir.
        mb.Entity<PaymentRequestRecord>(b =>
        {
            b.HasKey(r => r.Id);
            b.Property(r => r.Id).ValueGeneratedNever();
            b.HasOne(r => r.License).WithMany()
                .HasForeignKey(r => r.LicenseId).OnDelete(DeleteBehavior.Cascade);
            // Metin BIN2 (bellekte ordinal yeniden denetimle aynı eşitlik);
            // indeks ve kilit ise özet üzerinde, çünkü SQL'in = karşılaştırması
            // sondaki boşluğu harmandan bağımsız yutar (§2).
            b.Property(r => r.PersonKey).HasMaxLength(PaymentRequestRecord.PersonKeyMaxLength).IsRequired()
                .UseCollation(PaymentRequestRecord.PersonKeyCollation);
            b.Property(r => r.PersonKeyHash).HasMaxLength(PaymentRequestRecord.HashLength).IsFixedLength().IsRequired();
            // Varsayılan harman: defterdeki SaleScope ile aynı karşılaştırma anlamı.
            b.Property(r => r.ScopeKey).HasMaxLength(PaymentRequestRecord.ScopeKeyMaxLength).IsRequired();
            b.Property(r => r.OwnerWpfCustomerId).HasMaxLength(PaymentRequestRecord.WpfCustomerIdMaxLength).IsRequired();
            b.Property(r => r.MachineName).HasMaxLength(PaymentRequestRecord.MachineNameMaxLength);
            b.Property(r => r.ProductTotal).HasPrecision(18, 2);
            b.Property(r => r.TotalBeforeBalance).HasPrecision(18, 2);
            b.Property(r => r.NetAmount).HasPrecision(18, 2);
            b.Property(r => r.AppliedAmount).HasPrecision(18, 2);
            // İstekteki kargo ayarı (banka havalesi S3a, spec 2026-10-10 §4.6.1-2): begin yazar. Boş = S3a öncesi kira,
            // kirasız kayıt, geri alma penceresi ya da istek anında kargo kapalı; S3a kirasını boş eşik değil
            // RecipientPaysAtRequest ayırır.
            b.Property(r => r.ShippingThresholdAtRequest).HasPrecision(18, 2);
            b.Property(r => r.ShippingFeeAtRequest).HasPrecision(18, 2);
            b.Property(r => r.RequestHash).HasMaxLength(PaymentRequestRecord.HashLength).IsFixedLength().IsRequired();
            // DEFAULT 0: kolonu vermeyen ham INSERT (CLI, test) ona düşer.
            b.Property(r => r.Version).HasDefaultValue(0).IsConcurrencyToken();
            // DM6: kişi×kapsamda tek Sending. Yarışın hakemi bu indeks; ihlal
            // adıyla tanınır ve 409 in-progress-elsewhere olur (§6.4-h).
            b.HasIndex(r => new { r.LicenseId, r.PersonKeyHash, r.ScopeKey })
                .IsUnique()
                .HasFilter(PaymentRequestRecord.SendingIndexFilter)
                .HasDatabaseName(PaymentRequestRecord.SendingIndexName);
            // Kişi×kapsamın geçmişi (§6.4-c, e; GET payment-requests).
            b.HasIndex(r => new { r.LicenseId, r.PersonKeyHash, r.ScopeKey, r.StartedAt });
            b.HasMany(r => r.Members).WithOne(m => m.Record)
                .HasForeignKey(m => m.RecordId).OnDelete(DeleteBehavior.Cascade);
            b.HasMany(r => r.RecordOrders).WithOne(o => o.Record)
                .HasForeignKey(o => o.RecordId).OnDelete(DeleteBehavior.Cascade);
        });

        // Üye kesişimi (§6.4-d, e): WpfCustomerId ham Id (GUID'siz üyeler dahil).
        mb.Entity<PaymentRequestMember>(b =>
        {
            b.HasKey(m => new { m.RecordId, m.WpfCustomerId });
            b.Property(m => m.WpfCustomerId).HasMaxLength(PaymentRequestRecord.WpfCustomerIdMaxLength);
            b.Property(m => m.ScopeKey).HasMaxLength(PaymentRequestRecord.ScopeKeyMaxLength).IsRequired();
            b.HasIndex(m => new { m.LicenseId, m.WpfCustomerId, m.ScopeKey });
        });

        // İsteğin kapsadığı siparişler (Covers, §6.4). PriceAtRequest: istek anındaki fiyat (banka havalesi S3a).
        mb.Entity<PaymentRequestRecordOrder>(b =>
        {
            b.HasKey(o => new { o.RecordId, o.OrderId });
            // Elle gir adaylarının ödeme isteği geçmişi siparişten kayda doğru aranır.
            b.HasIndex(o => new { o.LicenseId, o.OrderId });
            b.Property(o => o.PriceAtRequest).HasPrecision(18, 2);
        });

        mb.Entity<Shopper>(b =>
        {
            b.HasKey(s => s.Id);
            b.Property(s => s.FullName).HasMaxLength(200).IsRequired();
            b.Property(s => s.Phone).HasMaxLength(20).IsRequired();
            // Filtreli unique: telefonu yalnızca YAŞAYAN kayıtlar rezerve eder.
            // Silme talebi işlenince telefon boşaltılıyor (KVKK: kimliğin en
            // güçlü tekil alanı o); filtresiz unique olsaydı ikinci purge
            // ikinci boş telefonla çakışırdı. Ayrıca doğru davranış da bu:
            // hesabı silinen kişi aynı numarayla yeniden kayıt olabilmeli.
            b.HasIndex(s => s.Phone)
             .HasFilter("[DeletedAt] IS NULL")
             .IsUnique();
            b.Property(s => s.PasswordHash).HasMaxLength(256).IsRequired();
            b.Property(s => s.Address).HasMaxLength(500).IsRequired();
            b.Property(s => s.Email).HasMaxLength(256);
            b.Property(s => s.TcProtected).HasColumnName("Tc").HasMaxLength(Services.Privacy.TcknProtector.ProtectedMaxLength);
            // Opt-in: ticari ileti izni varsayılan kapalı. İzin yalnızca kayıt
            // ekranındaki açık onay kutusundan (register SmsConsent=true) gelir.
            b.Property(s => s.SmsConsent).HasDefaultValue(false);
            b.Property(s => s.SmsConsentSource).HasMaxLength(32);
            // R10-S02: Silme yarışı jetonu. Purge'den ÖNCE okunmuş ama
            // purge'den SONRA kaydedilen bir PATCH, temizlenmiş
            // FullName/Address/Email'i geri dolduruyordu — yetki kontrolü
            // sağlamdı, açık yalnız uçuştaki isteğin geç tamamlanmasıydı.
            // Jeton UPDATE'e "WHERE DeletedAt = okunan değer" ekler; geç yazan
            // DbUpdateConcurrencyException alır ve controller 409 döner.
            // Bilerek rowversion DEĞİL: sorun yalnız silinme yarışı, her
            // profil güncellemesini last-write-wins'ten çıkarmak kapsam aşımı
            // olurdu (desen: ShopperRefreshToken.RevokedAt jetonu).
            b.Property(s => s.DeletedAt).IsConcurrencyToken();
            // R10-S03: OTP üretim yarışı jetonu. IssueWithHandleAsync kontrol
            // sorguları (cooldown/kota) ile INSERT'i ayrı adımlarda yapıyor;
            // aynı shopper için iki eşzamanlı üretim ikisi de kontrolleri
            // geçip iki geçerli kod ekleyebiliyordu. Bu alan kod satırı
            // eklemesiyle AYNI SaveChanges'ta güncellenir → shopper başına
            // CAS; kaybeden DbUpdateConcurrencyException alır ve null döner
            // (throttle semantiği). Kota/cooldown bu alandan OKUNMAZ.
            b.Property(s => s.LastResetCodeIssuedAt).IsConcurrencyToken();
        });

        mb.Entity<IysConsent>(b =>
        {
            b.HasKey(c => c.Id);
            b.Property(c => c.BrandCode).HasMaxLength(16).IsRequired();
            b.Property(c => c.ChannelType).HasMaxLength(16).IsRequired();
            b.Property(c => c.RecipientType).HasMaxLength(16).IsRequired();
            b.Property(c => c.Recipient).HasMaxLength(20).IsRequired();

            // Enum'lar STRING olarak saklanır: admin SQL'inde ve yedek
            // dökümünde "Onay"/"Confirmed" okunur, "1"/"2" değil.
            b.Property(c => c.Status).HasConversion<string>().HasMaxLength(16);
            b.Property(c => c.LastVerifiedStatus).HasConversion<string>().HasMaxLength(16);
            b.Property(c => c.PushState).HasConversion<string>().HasMaxLength(16);

            b.Property(c => c.SourceCode).HasMaxLength(32);
            b.Property(c => c.LastError).HasMaxLength(500);

            // İYS'nin kendi anahtarı. Aynı numaraya iki eşzamanlı olay
            // gelirse ikinci INSERT burada patlar — tek satır garantisi.
            b.HasIndex(c => new { c.BrandCode, c.ChannelType, c.RecipientType, c.Recipient })
                .IsUnique();

            // Push ve doğrulama işlerinin tarama yolu.
            b.HasIndex(c => new { c.PushState, c.NextVerifyAt });
        });

        mb.Entity<IysConsentEvent>(b =>
        {
            b.HasKey(e => e.Id);
            b.Property(e => e.Recipient).HasMaxLength(20).IsRequired();
            b.Property(e => e.EventType).HasConversion<string>().HasMaxLength(16);
            b.Property(e => e.Status).HasConversion<string>().HasMaxLength(16);
            b.Property(e => e.SourceTable).HasMaxLength(64);
            b.Property(e => e.ProofIp).HasMaxLength(64);
            b.Property(e => e.ProofUserAgent).HasMaxLength(512);
            b.Property(e => e.ApiResponseCode).HasMaxLength(16);
            b.Property(e => e.ApiResponseBody).HasMaxLength(2000);
            b.Property(e => e.ErrorCode).HasMaxLength(32);
            b.Property(e => e.BrandCode).HasMaxLength(16);
            // "Bu numaranın TÜM markalardaki geçmişi" — kiracıdan bağımsız denetim.
            b.HasIndex(e => new { e.Recipient, e.OccurredAt });

            // Kiracı kapsamlı denetim: "şu yayıncının şu numaraya ait olayları".
            // Tarama korkusu değil — üstteki index bu sorguyu da seek'le karşılar
            // (Recipient yüksek seçicilikte, LicenseId artık filtreye düşer).
            // Kazanç, artık filtrenin kalkması: okunan her satır zaten doğru
            // kiracıya ait olur. İki index birbirini gereksiz kılmıyor; ilki
            // marka-üstü, ikincisi marka-içi sorunun yolu.
            // Not: alıcısız kiracı taraması (WHERE LicenseId=@l ORDER BY OccurredAt)
            // kolon sırası yüzünden yine sort yer — o sorgu gerekirse ayrı index ister.
            b.HasIndex(e => new { e.LicenseId, e.Recipient, e.OccurredAt });

            // Masaüstünden bildirilen SMS reddinin tekrar anahtarı: aynı istek kimliğiyle ikinci olay
            // yazılamaz (LicensesSmsRevocationsController). Ön denetim sıralı tekrarı yakalar; ilk istek
            // sürerken gelen tekrarı yalnız bu indeks yakalar. Filtre ŞART: uygulama profili ve form
            // olayları aynı SourceId'yi (shopper / gönderim kimliği) her kayıtta yeniden taşır.
            b.HasIndex(e => new { e.LicenseId, e.SourceId })
                .HasDatabaseName("IX_IysConsentEvents_DesktopSmsRevocation")
                .HasFilter($"[SourceTable] = N'{IysConsentEvent.DesktopRevocationSource}'")
                .IsUnique();
        });

        mb.Entity<ShopperBroadcasterLink>(b =>
        {
            b.HasKey(l => l.Id);
            b.HasOne(l => l.Shopper).WithMany().HasForeignKey(l => l.ShopperId)
             .OnDelete(DeleteBehavior.Cascade);
            b.HasOne(l => l.License).WithMany().HasForeignKey(l => l.LicenseId)
             .OnDelete(DeleteBehavior.Cascade);
            // Filtered unique: only one active link per (Shopper, License) pair.
            // Historical (left) rows are allowed to coexist so re-join creates a new row.
            b.HasIndex(l => new { l.ShopperId, l.LicenseId })
             .HasFilter("[LeftAt] IS NULL")
             .IsUnique();
            b.HasIndex(l => new { l.LicenseId, l.JoinedAt });
            b.Property(l => l.Platform).HasMaxLength(32).IsRequired();
            b.Property(l => l.Username).HasMaxLength(128).IsRequired();
        });

        mb.Entity<WpfCustomerProjection>(b =>
        {
            b.HasKey(c => c.Id);
            b.HasOne(c => c.License).WithMany().HasForeignKey(c => c.LicenseId)
             .OnDelete(DeleteBehavior.Cascade);
            b.Property(c => c.Platform).HasMaxLength(32).IsRequired();
            b.Property(c => c.Username).HasMaxLength(128).IsRequired();
            // BIN2: varsayılan (CI_AS) collation "ayşe🌸" ile "ayşe"yi EŞİT
            // sayabiliyor (emoji/tam genişlikli harfler göz ardı edilir) —
            // C# tarafı (Dictionary, InMemory testleri) ise TAM eşitlik
            // karşılaştırır. Tekil indeksten ÖNCE bu fark yanlış birleştirmeye,
            // SONRA ise aynı anahtarda takılıp kalan bir 409 döngüsüne yol
            // açar. BIN2 bayt-bayt (ordinal) karşılaştırır — SQL Server'ın bu
            // kolon üzerindeki eşitlik fikri C#'ınkiyle birebir aynı olsun diye.
            b.Property(c => c.IdentityKey).HasMaxLength(128).IsRequired()
             .UseCollation("Latin1_General_100_BIN2");
            b.Property(c => c.FullName).HasMaxLength(200);
            b.Property(c => c.DisplayName).HasMaxLength(200);
            // BIN2 (ortak bakiye M5, spec 2026-10-11 §3.1): kişi eşitliği WPF'teki gibi ordinal. BIN2 harf farkını
            // SQL'de ayırır; sondaki boşluğu SQL '=' hiçbir harmanda ayırmaz — onu bellekteki süzgeç ayırır
            // (PersonMembership). Emsal IdentityKey.
            b.Property(c => c.GroupId).HasMaxLength(64).UseCollation("Latin1_General_100_BIN2");
            b.Property(c => c.Phone).HasMaxLength(20);
            b.Property(c => c.Address).HasMaxLength(500);
            b.Property(c => c.City).HasMaxLength(64);
            b.Property(c => c.District).HasMaxLength(64);
            b.Property(c => c.Email).HasMaxLength(254);
            b.Property(c => c.TcknProtected).HasColumnName("Tckn")
             .HasMaxLength(Services.Privacy.TcknProtector.ProtectedMaxLength);
            b.Property(c => c.Notes).HasMaxLength(2000);
            b.Property(c => c.BlacklistReason).HasMaxLength(500);
            // Fatura bloğu (şirket adına fatura, spec 2026-12-23 §9): dokuz nullable kolon, sınırlar CustomerFieldMerge'deki
            // gibi; vergi no TCKN gibi şifreli, şifreli metin kırpılmaz.
            b.Property(c => c.InvoiceTitle).HasMaxLength(200);
            b.Property(c => c.InvoiceTaxNumberProtected).HasMaxLength(Services.Privacy.TcknProtector.ProtectedMaxLength);
            b.Property(c => c.InvoiceTaxOffice).HasMaxLength(100);
            b.Property(c => c.InvoiceCity).HasMaxLength(64);
            b.Property(c => c.InvoiceDistrict).HasMaxLength(64);
            b.Property(c => c.InvoiceAddress).HasMaxLength(500);
            b.Property(c => c.PurgedAt).IsConcurrencyToken();
            // Yazım düzeltmesi (spec 2026-12-22 §10 adım 4): satırı asıl kayıt
            // diye okumuş bir yazım, arada kopyaya dönmüş satıra 0 satır
            // günceller ve eşzamanlılık hatası alır; itişin yeniden denemesi
            // taze okur ve kopya yoluna girer. Şemaya yansımaz.
            // Jeton yalnız itişi değil, satırı izleyip SaveChanges ile yazan
            // her yolu bağlar: okuma ile kayıt arasında satır kopyaya dönerse
            // (birleştirme işi, itişin devralması, yazım düzeltmesi) kayıt
            // düşer, işlem geri alınır, kopyaya bayat yazım gitmez. Birleştirme
            // ve gruplama işleri bu hatayı grup başına atlayıp sayar. KVKK
            // silmesi (ShopperPurgeService.PurgeAsync) projeksiyon çakışmasında
            // işlemi geri alıp bir kez baştan dener: taze okuma bağlantının
            // kaydını kopya zinciriyle asıl kayda çözer; ikinci denemede de
            // düşerse meşgul iletisi, hiçbir satır yazılmaz, talep açık kalır
            // (işlemsiz InMemory'de hata çağırana çıkar).
            // ExecuteUpdate ile yazanlar (anahtar onarımı) jetonu görmez.
            b.Property(c => c.MergedIntoId).IsConcurrencyToken();
            // Eşzamanlılık jetonu DEĞİL — bugünkü yazıcıların davranışını
            // değiştirmemek için (jetonlar PurgedAt ve MergedIntoId).
            ConfigureChangeSeq(b.Property(c => c.ChangeSeq));
            b.HasIndex(c => new { c.LicenseId, c.Platform, c.Username });
            // Kişi başına TEK asıl kayıt. Filtre kopyaları (MergedIntoId dolu)
            // anahtarlarına bakmadan dışarıda bırakır; boş anahtar (yalnız
            // boşluktan oluşan eski kullanıcı adı) kimlik değildir. Kopyanın
            // anahtarı çoğunlukla asılınkiyle aynıdır, ama yazım düzeltmesinde
            // (T kendi yazımını korur, spec 2026-12-22 §9) ve "@" ikizi
            // birleştirmesinde farklıdır: kopyanın anahtarında asıl kayıt
            // kalmaz, o yazımla sonradan açılan başka bir asıl kayıt (S5 kural
            // 1) indekse çarpmaz.
            // Uygulama kontrolü yarışı kapatamaz; kuralı veritabanı koyar.
            // MergedIntoId'ye öz-FK EKLEME: devralmada EF'in tablo içi sırası
            // (önce S UPDATE, sonra W INSERT) tersine döner ve her denemede 2601 olur.
            b.HasIndex(c => new { c.LicenseId, c.Platform, c.IdentityKey })
             .IsUnique()
             .HasFilter(Services.CustomerSync.CustomerIdentityIndex.Filter)
             .HasDatabaseName(Services.CustomerSync.CustomerIdentityIndex.Name);
            b.HasIndex(c => new { c.LicenseId, c.ChangeSeq });
            // Kişi sorgusu (PersonMembership): lisansın asıl, gruplu kayıtları. Bugüne kadar GroupId'de indeks yoktu
            // ve kişi sorgusu lisansın bütün kayıtlarını tarıyordu (spec §3.1).
            b.HasIndex(c => new { c.LicenseId, c.GroupId })
             .HasFilter("[MergedIntoId] IS NULL AND [GroupId] IS NOT NULL");
            // Kopya (MergedIntoId dolu) bir YÖNLENDİRMEDİR, müşteri değil: kişisel
            // alanları boş. Kullanıcı adı ve anahtarı çoğunlukla asıl kayıtla
            // aynıdır; yazım düzeltmesinde (spec 2026-12-22 §9) ve "@" ikizinde
            // kopya kendi yazımını korur, farklıdır. Varsayılan sorgulardan
            // GİZLİ — panel listesi, Shopper eşleştirme, banka eşleştirmesi, eski
            // `since` ucu hep yalnız asıl kaydı görmeli (2026-10-06 taraması:
            // filtresiz ~12 okuma yeri kopyayı ya ikinci müşteri ya da "belirsiz"
            // eşleşme sayıyordu). Gizlilik anahtardan bağımsızdır: adla ya da
            // anahtarla arayan okuma farklı anahtarlı kopyayı da görmez, o yazımın
            // asıl kaydı yoksa eşleşme yoktur (eski yazımı asıl kayda yalnız
            // takma ad ve düzeltme kaydı bağlar, §9). Kopyayı görmesi GEREKEN yerler
            // açıkça IgnoreQueryFilters() ister ve hiçbiri onu asılın anahtarıyla
            // aramaz (Id, MergedIntoId zinciri ya da kolonun tamamı): sync ucunun
            // Id araması, kimlik anahtarı onarımı (her satırın anahtarı kendi
            // adından), TCKN bekçisi (kolonun tamamını tarar), CustomerIdResolver
            // (müşteri Id'si kabul eden uçlar kopyayı onunla asıl kayda çözer),
            // değişiklik akışı (kopyayı yönlendirme olarak taşır), birleştirme
            // işi (CustomerIdentityMergeJob — lisansları ve zincirleri bulur).
            b.HasQueryFilter(p => p.MergedIntoId == null);
        });

        // Yazım düzeltmesinin takma adı (spec 2026-12-22 §9). Lisans, platform ve anahtar başına tek kaldırılmamış satır;
        // anahtar projeksiyonunkiyle aynı harmanda (BIN2, ordinal eşitlik). Projeksiyona yabancı anahtar YOK: hedef
        // kopyaya dönebilir, okuyucu zinciri izler.
        mb.Entity<CustomerUsernameAlias>(b =>
        {
            b.HasKey(a => a.Id);
            b.HasOne<License>().WithMany()
                .HasForeignKey(a => a.LicenseId).OnDelete(DeleteBehavior.Cascade);
            b.Property(a => a.Platform).HasMaxLength(32).IsRequired();
            b.Property(a => a.IdentityKey).HasMaxLength(128).IsRequired()
                .UseCollation("Latin1_General_100_BIN2");
            b.Property(a => a.Username).HasMaxLength(128).IsRequired();
            b.HasIndex(a => new { a.LicenseId, a.Platform, a.IdentityKey })
                .IsUnique()
                .HasFilter(Services.CustomerSync.UsernameFix.CustomerUsernameAliasIndex.Filter)
                .HasDatabaseName(Services.CustomerSync.UsernameFix.CustomerUsernameAliasIndex.Name);
            // Kart ve kimlik kuralı: asıl kayda hedeflenen takma adlar.
            b.HasIndex(a => new { a.LicenseId, a.TargetCustomerId });
        });

        // Düzeltmenin kalıcı kaydı ve gönderim listesi (§13). Projeksiyona ve form gönderimine yabancı anahtar YOK:
        // silinen gönderim listeyi kilitlemesin, ikinci bir kaskad yolu doğmasın.
        mb.Entity<CustomerUsernameFixRecord>(b =>
        {
            b.HasKey(r => r.Id);
            b.HasOne<License>().WithMany()
                .HasForeignKey(r => r.LicenseId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(r => new { r.LicenseId, r.RealCustomerId });
            b.HasIndex(r => new { r.LicenseId, r.WrongCustomerId });
        });

        mb.Entity<CustomerUsernameFixSubmission>(b =>
        {
            b.HasKey(s => new { s.FixRecordId, s.IntakeFormSubmissionId });
            b.HasOne<CustomerUsernameFixRecord>().WithMany()
                .HasForeignKey(s => s.FixRecordId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(s => s.IntakeFormSubmissionId);
        });

        mb.Entity<ShopperPushDevice>(b =>
        {
            b.HasKey(d => d.Id);
            b.HasOne(d => d.Shopper).WithMany().HasForeignKey(d => d.ShopperId)
             .OnDelete(DeleteBehavior.Cascade);
            b.Property(d => d.DeviceId).HasMaxLength(64).IsRequired();
            b.Property(d => d.Platform).HasMaxLength(16).IsRequired();
            b.Property(d => d.PushToken).HasMaxLength(512).IsRequired();
            b.HasIndex(d => new { d.ShopperId, d.DeviceId }).IsUnique();
        });

        mb.Entity<PaymentSubmissionAudit>(b =>
        {
            b.HasKey(a => a.Id);
            b.Property(a => a.IpAddress).HasMaxLength(45).IsRequired();
            b.Property(a => a.UserAgent).HasMaxLength(512).IsRequired();
            b.Property(a => a.FraudFlags).HasMaxLength(256).IsRequired();
            b.Property(a => a.ParserConfidence).HasMaxLength(16).IsRequired();
            b.Property(a => a.Outcome).HasMaxLength(40).IsRequired();
            b.HasIndex(a => a.PaymentId);
            b.HasIndex(a => a.CreatedAt);
            b.HasIndex(a => new { a.LicenseId, a.CreatedAt });   // for license-level rate limit window queries
            // Alıcı başına saatlik pencere sorgusu. Reddedilen denemeler de bu
            // tabloya yazıldığından satır sayısı artık istek sayısı kadar; aynı
            // sorgunun indekssiz hâli tam da kötüye kullanım anında pahalılaşırdı.
            b.HasIndex(a => new { a.ShopperId, a.CreatedAt });
        });

        mb.Entity<ShopperRefreshToken>(b =>
        {
            b.HasKey(t => t.Id);
            b.HasOne(t => t.Shopper).WithMany().HasForeignKey(t => t.ShopperId)
             .OnDelete(DeleteBehavior.Cascade);
            b.Property(t => t.TokenHash).HasMaxLength(64).IsRequired();
            b.HasIndex(t => t.TokenHash);
            b.Property(t => t.ReplacedByTokenHash).HasMaxLength(64);
            b.Property(t => t.CreatedByIp).HasMaxLength(45);
            // Gerekçe için RefreshToken eşlemesindeki nota bakın; müşteri
            // token'ının ömrü 90 gün olduğu için buradaki açık daha da uzun
            // yaşardı.
            b.Property(t => t.RevokedAt).IsConcurrencyToken();
        });

        mb.Entity<ShopperSupportRequest>(b =>
        {
            b.HasKey(r => r.Id);
            b.HasOne(r => r.Shopper).WithMany().HasForeignKey(r => r.ShopperId)
             .OnDelete(DeleteBehavior.Cascade);
            b.HasOne(r => r.License).WithMany().HasForeignKey(r => r.LicenseId)
             .OnDelete(DeleteBehavior.Cascade);
            b.Property(r => r.Kind).HasMaxLength(32).IsRequired();
            b.HasIndex(r => new { r.LicenseId, r.ResolvedAt, r.CreatedAt });
        });

        mb.Entity<ShopperDeletionRequest>(b =>
        {
            b.HasKey(r => r.Id);
            b.Property(r => r.PhoneAtRequest).HasMaxLength(20).IsRequired();
            b.Property(r => r.HandledBy).HasMaxLength(256);
            b.Property(r => r.Notes).HasMaxLength(1024);
            // Admin panelindeki bekleyen listesi ve sayaç bu index üstünden.
            b.HasIndex(r => new { r.HandledAt, r.RequestedAt });
            // Aynı shopper'ın bekleyen ikinci talep açmasını engeller; ikinci
            // kez "sil" demek yeni bir iş yaratmamalı.
            b.HasIndex(r => r.ShopperId)
             .HasFilter("[HandledAt] IS NULL")
             .IsUnique();
        });

        mb.Entity<OrphanedMediaObject>(b =>
        {
            b.HasKey(o => o.Id);
            b.Property(o => o.ObjectKey).HasMaxLength(512).IsRequired();
            b.Property(o => o.LastError).HasMaxLength(1024);
            // Tekil anahtar: aynı nesne için ikinci bir kuyruk satırı açılmaz,
            // var olan satırın deneme sayacı artar. Aksi hâlde her purge
            // tekrarı kuyruğa kopya ekler ve "kaç nesne yetim" sorusunun
            // cevabı şişerdi.
            b.HasIndex(o => o.ObjectKey).IsUnique();
            // Temizlik işinin taradığı liste: silinmemişler, en eskiden yeniye.
            b.HasIndex(o => new { o.DeletedAt, o.LastAttemptAt });
        });

        mb.Entity<LicenseMediaPurgeTask>(b =>
        {
            b.HasKey(t => t.Id);
            b.Property(t => t.LastError).HasMaxLength(1024);
            // Lisansa FK YOK: satır, lisans satırı silindikten sonra yaşamak için var. Bir lisans bir kez silinir.
            b.HasIndex(t => t.LicenseId).IsUnique();
            // İşin taradığı liste: kapanmamışlar, zamanı gelenler.
            b.HasIndex(t => new { t.CompletedAt, t.NextAttemptAt });
        });

        mb.Entity<ShopperPasswordResetCode>(b =>
        {
            b.HasKey(c => c.Id);
            // FK→Shopper tek cascade yolu (Shopper kök entity, multiple-path yok).
            b.HasOne(c => c.Shopper).WithMany().HasForeignKey(c => c.ShopperId)
             .OnDelete(DeleteBehavior.Cascade);
            b.Property(c => c.CodeHash).HasMaxLength(256).IsRequired();
            b.Property(c => c.RequestIp).HasMaxLength(45);
            // Deneme sayacı eşzamanlılık jetonu. Kaba kuvvet denemesi tek koddan
            // paralel istek yollarsa hepsi AttemptCount'u aynı değerden okur ve
            // aynı değeri yazar; sayaç bir tur atlar, tavan hiç dolmaz. Jeton
            // sayesinde UPDATE ... WHERE AttemptCount = okunan olur; ikinci
            // yazan patlar ve reddedilir (VerifyAndConsumeAsync).
            b.Property(c => c.AttemptCount).IsConcurrencyToken();
            // Rate-limit / en-son-kod sorguları için.
            b.HasIndex(c => new { c.ShopperId, c.CreatedAt });
            // Global günlük tavan sorgusu (CreatedAt >= bugün).
            b.HasIndex(c => c.CreatedAt);
        });

        mb.Entity<CustomerBalance>(b =>
        {
            b.HasKey(c => c.Id);
            // License cascade = primary cleanup path. WpfCustomer FK NoAction —
            // SQL Server "multiple cascade paths" hatasını önler (WpfCustomerProjection
            // de License'a cascade, çift yol oluşurdu). License silinince zaten
            // CustomerBalance bu cascade ile temizlenir; WpfCustomerProjection
            // tek başına silinmiyor (yalnızca License cascade'iyle).
            b.HasOne(c => c.License).WithMany().HasForeignKey(c => c.LicenseId)
             .OnDelete(DeleteBehavior.Cascade);
            b.HasOne(c => c.WpfCustomer).WithMany().HasForeignKey(c => c.WpfCustomerId)
             .OnDelete(DeleteBehavior.NoAction);
            b.Property(c => c.Balance).HasPrecision(18, 2);
            b.HasIndex(c => new { c.LicenseId, c.WpfCustomerId }).IsUnique();
            // F02 (2026-09-09 denetimi): Balance okuma-hesapla-yazma ile
            // güncelleniyor; token olmadan eşzamanlı iki yazım birbirini ezip
            // cache'i ledger toplamından koparabiliyordu. UpdatedAt her yazımda
            // zaten ilerletiliyor → doğal concurrency token (bkz. RefreshToken.RevokedAt).
            b.Property(c => c.UpdatedAt).IsConcurrencyToken();
        });

        mb.Entity<CustomerBalanceTransaction>(b =>
        {
            b.HasKey(t => t.Id);
            b.HasOne(t => t.License).WithMany().HasForeignKey(t => t.LicenseId)
             .OnDelete(DeleteBehavior.Cascade);
            b.HasOne(t => t.WpfCustomer).WithMany().HasForeignKey(t => t.WpfCustomerId)
             .OnDelete(DeleteBehavior.NoAction);
            b.Property(t => t.Amount).HasPrecision(18, 2);
            b.Property(t => t.OriginalAmount).HasPrecision(18, 2);
            b.Property(t => t.ShippingDeducted).HasPrecision(18, 2);
            b.Property(t => t.Kind).HasMaxLength(32).IsRequired();
            b.Property(t => t.Reason).HasMaxLength(500);
            b.HasIndex(t => new { t.LicenseId, t.WpfCustomerId, t.CreatedAt });
            // N01 (2026-09-10 denetimi): bir hareket en fazla BİR kez geri
            // alınabilir. Controller'daki "zaten reversed mı" ön kontrolü
            // check-then-insert olduğundan yarışta iki isteği de geçirebiliyor;
            // hakem bu filtered unique index. Kaybeden SaveChanges'te unique
            // ihlali alır, Reverse action'ı bunu 409'a çevirir.
            b.HasIndex(t => t.ReversesTransactionId)
             .IsUnique()
             .HasFilter("[ReversesTransactionId] IS NOT NULL");
            // R4-03: uzlaştırma sorgusunun ("bu müşterinin bu kapsamında
            // geri alınmamış düşüm var mı?") tek indeksi. Filtreli: satırların
            // ezici çoğunluğu kapsamsız (iade/reversal ve eski istemciler),
            // onları indekste taşımanın anlamı yok.
            b.Property(t => t.SaleScope)
             .HasMaxLength(CustomerBalanceTransaction.SaleScopeMaxLength);
            b.HasIndex(t => new { t.LicenseId, t.WpfCustomerId, t.SaleScope })
             .HasFilter("[SaleScope] IS NOT NULL");
            // Ortak bakiye (spec §3.1): grup okuması ve geri alma. TEKİL DEĞİL — bir grubun bütün satırları (çapa ve
            // bacaklar) aynı DrawGroupId'yi taşır. Bacak başına (DrawGroupId, WpfCustomerId) tekilliği de kurulamaz:
            // kimlik birleşmesi aynı çekimin iki bacağını aynı satıra taşıyabilir (CustomerIdentityMerger).
            b.HasIndex(t => t.DrawGroupId)
             .HasFilter("[DrawGroupId] IS NOT NULL")
             .HasDatabaseName("IX_CustomerBalanceTransactions_DrawGroupId");
            // İade paketinin alacak bağı lisans sınırını taşısın diye (bkz. ReturnBatch): (LicenseId, Id) tekil.
            b.HasAlternateKey(t => new { t.LicenseId, t.Id });
        });

        // Ortak bakiye denetiminin taban çizgisi (spec §3.1, §7.3). Projeksiyona FK yok, çünkü
        // WpfCustomerId = Guid.Empty lisans işaret satırıdır (hiçbir projeksiyona karşılık gelmez). Lisans silinince cascade.
        mb.Entity<PersonBalanceBaseline>(b =>
        {
            b.HasKey(x => new { x.LicenseId, x.WpfCustomerId });
            b.HasOne<License>().WithMany().HasForeignKey(x => x.LicenseId).OnDelete(DeleteBehavior.Cascade);
            b.Property(x => x.Balance).HasPrecision(18, 2);
            b.Property(x => x.LedgerSum).HasPrecision(18, 2);
        });

        mb.Entity<SmsCampaign>(b =>
        {
            b.HasKey(c => c.Id);
            b.HasOne(c => c.License).WithMany().HasForeignKey(c => c.LicenseId)
             .OnDelete(DeleteBehavior.Cascade);
            b.Property(c => c.MessageBody).HasMaxLength(2000).IsRequired();
            b.Property(c => c.Status).HasMaxLength(16).IsRequired();
            // NetgsmAccount.Header ile aynı sınır: değer oradan kopyalanıyor.
            b.Property(c => c.SenderHeader).HasMaxLength(11);
            // F08: iki job aynı kampanyayı aynı anda üstlenemesin — claim
            // yazımı CAS olur, kaybeden DbUpdateConcurrencyException alır.
            b.Property(c => c.ClaimedAt).IsConcurrencyToken();
            b.HasIndex(c => new { c.LicenseId, c.CreatedAt });
            // F09: aynı istemci eylemi (retry dahil) ikinci kampanya açamasın.
            // Filtreli: eski istemcilerin null anahtarları birbirine çarpmaz.
            b.HasIndex(c => new { c.LicenseId, c.ClientRequestId })
             .IsUnique()
             .HasFilter("[ClientRequestId] IS NOT NULL");
        });

        mb.Entity<SmsCampaignRecipient>(b =>
        {
            b.HasKey(r => r.Id);
            b.HasOne(r => r.Campaign).WithMany().HasForeignKey(r => r.CampaignId)
             .OnDelete(DeleteBehavior.Cascade);
            b.Property(r => r.Phone).HasMaxLength(20).IsRequired();
            b.Property(r => r.Status).HasMaxLength(16).IsRequired();
            b.Property(r => r.Error).HasMaxLength(500);
            b.Property(r => r.ProviderJobId).HasMaxLength(64);
            // Görev 16: kampanya düzeyindeki claim (yukarıdaki
            // SmsCampaign.ClaimedAt) bu yarışı KAPATMIYOR — o yoklama
            // gönderimden ÖNCE koşuyor, yarış ise gönderim ile sonuç yazımı
            // ARASINDA. Alıcı satırı da CAS'la talep edilmeli; kaybeden işçi
            // gönderim yapmadan geçer, yoksa aynı kişiye ikinci ticari SMS
            // gider (hem para hem 6563).
            b.Property(r => r.ClaimedAt).IsConcurrencyToken();
            b.HasIndex(r => r.CampaignId);
            // Ret bağlantısının kodu (spec 2026-12-25 §6.2). base62: büyük ve
            // küçük harf FARKLI kodlardır. SQL Server'ın varsayılan
            // karşılaştırması harf duyarsız — ikili karşılaştırma olmadan arama
            // ve tekillik "abcdefgh" ile "ABCDEFGH"yi aynı sayar. Filtreli:
            // kodu henüz atanmamış (null) satırlar birbirine çarpmaz.
            b.Property(r => r.OptOutCode)
             .HasMaxLength(Services.Sms.SmsOptOutLinks.CodeLength)
             .UseCollation("Latin1_General_100_BIN2");
            b.HasIndex(r => r.OptOutCode)
             .IsUnique()
             .HasFilter("[OptOutCode] IS NOT NULL");
        });

        mb.Entity<WhatsAppAccount>(b =>
        {
            b.HasKey(a => a.Id);
            b.HasOne(a => a.License).WithMany().HasForeignKey(a => a.LicenseId)
             .OnDelete(DeleteBehavior.Cascade);
            b.Property(a => a.WabaId).HasMaxLength(64).IsRequired();
            b.Property(a => a.PhoneNumberId).HasMaxLength(64).IsRequired();
            b.Property(a => a.DisplayPhoneNumber).HasMaxLength(20).IsRequired();
            b.Property(a => a.VerifiedName).HasMaxLength(200);
            b.Property(a => a.AccessTokenProtected).HasMaxLength(4000).IsRequired();
            b.Property(a => a.TwoStepPinProtected).HasMaxLength(4000);
            b.Property(a => a.Status).HasMaxLength(16).IsRequired();
            b.Property(a => a.LastError).HasMaxLength(500);
            // Webhook yönlendirmesi bu alandan tenant bulur → global unique.
            b.HasIndex(a => a.PhoneNumberId).IsUnique();
            b.HasIndex(a => a.LicenseId);
        });

        mb.Entity<NetgsmAccount>(b =>
        {
            b.HasKey(a => a.Id);
            b.Property(a => a.UpdatedAt).IsConcurrencyToken();
            b.HasOne(a => a.License).WithMany().HasForeignKey(a => a.LicenseId)
             .OnDelete(DeleteBehavior.Cascade);
            b.Property(a => a.UserCode).HasMaxLength(32).IsRequired();
            b.Property(a => a.PasswordProtected).HasMaxLength(4000).IsRequired();
            // Netgsm'de onaylı gönderici başlığı en fazla 11 karakter olabilir;
            // kolon gerçeğinden geniş olmasın.
            b.Property(a => a.Header).HasMaxLength(11).IsRequired();
            // IysConsent.BrandCode ile AYNI uzunluk — ikisi eşleştiriliyor.
            b.Property(a => a.BrandCode).HasMaxLength(16).IsRequired();
            // IysConsent gibi STRING saklanır: admin SQL'inde ve yedek dökümünde
            // "Verified" okunur, "1" değil. Enum olması şart — gönderim kapısı
            // fail-closed, serbest metinde bir harf kayması SMS'i sessizce kapatır.
            b.Property(a => a.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
            b.Property(a => a.LastError).HasMaxLength(500);
            // Boş marka global tekil index'te bir yer kapar ve marka→hesap
            // araması "" ile gerçek bir kiracının satırını döndürürdü.
            //
            // Yalnız "boş değil" yetmiyor: İYS marka kodları sayısal (731734),
            // ama SQL Server karşılaştırmada SONDAKİ boşluğu yok sayarken BAŞTAKİ
            // boşluğu saymaz — " 731734" tekil index'te ayrı bir anahtar olur.
            // İki lisans işletme gözüyle aynı markayı tutabilir ve
            // BrandCode == "731734" araması ikisinden yalnız birini görür; yani
            // index'in var olma sebebi ortadan kalkar. Sayısala daraltmak hem
            // baştaki boşluğu hem de diğer görünmez karakterleri kapatır.
            b.ToTable(t => t.HasCheckConstraint(
                "CK_NetgsmAccounts_BrandCode",
                "LEN([BrandCode]) > 0 AND [BrandCode] NOT LIKE '%[^0-9]%'"));
            // Bir lisans = bir hesap.
            b.HasIndex(a => a.LicenseId).IsUnique();
            // Marka kodu YALNIZ doğrulanmış hesaplar arasında tekil. Filtresiz
            // olsaydı marka kodunu yanlış yazan bir yayıncı o kodu global ve kalıcı
            // olarak işgal eder, gerçek sahibi kendi kurulumunu hiç tamamlayamazdı.
            // Güvenli: marka→hesap arayan her sorgu (GetBrandCodeAsync,
            // GetVerifiedByLicenseAsync, ListVerifiedAsync) zaten Verified süzüyor,
            // yani indeksin kapsamı aramanın kapsamıyla birebir.
            b.HasIndex(a => a.BrandCode).IsUnique().HasFilter("[Status] = 'Verified'");
        });

        // Banka (Obifin) tabloları. Lisansa DOĞRUDAN bağlı olanlar (ObifinConnections, BankAccounts,
        // BankTransactions, CustomerIbanMemories, PaymentMatchGaps, BankDecisionEvents, BankIbanStates, BankFeedAlerts) Licenses'a
        // Cascade FK taşır: KVKK purge (AdminCustomersController.Purge) lisansı siler ve gerisini
        // DB kaskadına bırakır — FK'sız bir tablo müşteri silindikten sonra IBAN hash'ini ve karşı
        // taraf adını yetim tutardı. BankConnections ve PaymentMatches lisansa ebeveynleri
        // üzerinden kaskadlanır; onlara ikinci bir Licenses FK'sı SQL Server'da çoklu kaskad
        // yolu (hata 1785) olurdu. Enum'lar NetgsmAccount gibi STRING: admin SQL'inde "Proposed"
        // okunur, "0" değil.
        mb.Entity<ObifinConnection>(b =>
        {
            b.HasKey(c => c.Id);
            b.HasOne(c => c.License).WithMany().HasForeignKey(c => c.LicenseId).OnDelete(DeleteBehavior.Cascade);
            // Bir lisans = bir Obifin kimliği + tek çekim imleci.
            b.HasIndex(c => c.LicenseId).IsUnique();
            b.Property(c => c.BaseUrl).HasMaxLength(200).IsRequired();
            b.Property(c => c.UserCode).HasMaxLength(200).IsRequired();
            b.Property(c => c.PasswordProtected).HasMaxLength(4000).IsRequired();
            b.Property(c => c.ApiKeyProtected).HasMaxLength(4000).IsRequired();
            b.Property(c => c.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
            b.Property(c => c.LastError).HasMaxLength(500);
        });

        mb.Entity<BankConnection>(b =>
        {
            b.HasKey(c => c.Id);
            // Licenses FK'sı BİLEREK yok — ObifinConnection üzerinden kaskadlanır (bkz. yukarı).
            // LicenseId yalnız kiracı süzgeci ve tekil index için.
            b.HasOne(c => c.ObifinConnection).WithMany().HasForeignKey(c => c.ObifinConnectionId).OnDelete(DeleteBehavior.Cascade);
            // Obifin'deki aynı banka API kaydı lisansta iki satır olamaz.
            b.HasIndex(c => new { c.LicenseId, c.BankaApiId }).IsUnique();
            b.Property(c => c.BankaKodu).HasMaxLength(32).IsRequired();
            b.Property(c => c.Label).HasMaxLength(80).IsRequired();
            b.Property(c => c.Status).HasConversion<string>().HasMaxLength(16).IsRequired();
            b.Property(c => c.LastError).HasMaxLength(500);
        });

        mb.Entity<BankAccount>(b =>
        {
            b.HasKey(a => a.Id);
            b.HasOne(a => a.License).WithMany().HasForeignKey(a => a.LicenseId).OnDelete(DeleteBehavior.Cascade);
            // Hesap tazeleme aynı Obifin hesabını ikinci satır olarak yazamaz.
            b.HasIndex(a => new { a.LicenseId, a.ObifinAccountId }).IsUnique();
            b.Property(a => a.BankaKodu).HasMaxLength(32).IsRequired();
            b.Property(a => a.IbanMasked).HasMaxLength(40).IsRequired();
            b.Property(a => a.IbanHash).HasMaxLength(64);
            b.Property(a => a.Currency).HasMaxLength(3).IsRequired();
            b.Property(a => a.NotificationNote).HasMaxLength(500);
            b.Property(a => a.ApprovedBy).HasMaxLength(256);
        });

        mb.Entity<BankTransaction>(b =>
        {
            b.HasKey(t => t.Id);
            b.HasOne(t => t.License).WithMany().HasForeignKey(t => t.LicenseId).OnDelete(DeleteBehavior.Cascade);
            // Aynı hareket iki kez yazılamaz — imleç geri sarsa bile yazım idempotent kalır.
            b.HasIndex(t => new { t.LicenseId, t.ObifinId }).IsUnique();
            // Gelen hareketler lisans içinde tarih penceresiyle aranır.
            b.HasIndex(t => new { t.LicenseId, t.Direction, t.OccurredAt });
            b.Property(t => t.BankaKodu).HasMaxLength(32).IsRequired();
            b.Property(t => t.Direction).HasConversion<string>().HasMaxLength(16).IsRequired();
            b.Property(t => t.Amount).HasPrecision(18, 2);
            b.Property(t => t.Currency).HasMaxLength(3).IsRequired();
            b.Property(t => t.Description).HasMaxLength(512);
            b.Property(t => t.TransactionCode).HasMaxLength(32);
            b.Property(t => t.CommonType).HasMaxLength(64);
            b.Property(t => t.BankReference).HasMaxLength(64);
            b.Property(t => t.CounterpartyIbanHash).HasMaxLength(64);
            b.Property(t => t.CounterpartyIbanMasked).HasMaxLength(40);
            b.Property(t => t.CounterpartyName).HasMaxLength(160);
            b.Property(t => t.CounterpartyTaxIdHash).HasMaxLength(64);
            // Hash sütunlarına yalnız 64 karakter hex (HMAC-SHA256) yazılabilir: ham IBAN/VKN'yi
            // yanlışlıkla buraya yazan bir kod yolu DB'de patlar, sessizce saklanmaz. NULL geçer
            // (karşı taraf bilgisi olmayan hareket).
            b.ToTable(tb =>
            {
                tb.HasCheckConstraint("CK_BankTransactions_CounterpartyIbanHash_Hex64",
                    "LEN([CounterpartyIbanHash]) = 64 AND [CounterpartyIbanHash] NOT LIKE '%[^0-9a-f]%'");
                tb.HasCheckConstraint("CK_BankTransactions_CounterpartyTaxIdHash_Hex64",
                    "LEN([CounterpartyTaxIdHash]) = 64 AND [CounterpartyTaxIdHash] NOT LIKE '%[^0-9a-f]%'");
            });
        });

        mb.Entity<PaymentMatch>(b =>
        {
            b.HasKey(m => m.Id);
            // Licenses FK'sı BİLEREK yok — BankTransaction üzerinden kaskadlanır (bkz. yukarı).
            b.HasOne(m => m.BankTransaction).WithMany().HasForeignKey(m => m.BankTransactionId).OnDelete(DeleteBehavior.Cascade);
            // Hareket başına tek öneri.
            b.HasIndex(m => m.BankTransactionId).IsUnique();
            // Bir dekont iki harekete bağlanamaz. Filtreli: dekontu henüz belli olmayan (null)
            // öneriler birbirine çarpmaz.
            b.HasIndex(m => m.PaymentId).IsUnique().HasFilter("[PaymentId] IS NOT NULL");
            b.HasIndex(m => new { m.LicenseId, m.Status });
            // Yeniden hesap (çekim sink'i, telafi taraması) ile insan kararı (dekont onayı bağdaştırması, admin elle
            // eşleme) aynı satıra yarışabilir; jeton olmadan önce okuyup sonra yazan insan kararını sessizce ezerdi
            // (eşleştiricinin insan-kararı kilidi yalnız sıralı çağrıları korur). Jetonu SaveChanges merkezî damgalar
            // (StampPaymentMatchVersions, bkz. NetgsmAccount): UpdatedAt'i atamayı unutan bir yazan da onu ilerletir.
            // Şema değişmez: yalnız UPDATE/DELETE'in WHERE'ine girer.
            b.Property(m => m.UpdatedAt).IsConcurrencyToken();
            b.Property(m => m.Layer).HasConversion<string>().HasMaxLength(32).IsRequired();
            b.Property(m => m.Status).HasConversion<string>().HasMaxLength(24).IsRequired();
            b.Property(m => m.Confidence).HasPrecision(4, 3);
            b.Property(m => m.Evidence).HasMaxLength(500);
            // Karar katmanı (spec 2026-10-10 §2.4). DEFAULT ve ValueGeneratedNever: bkz. Payment.Source. DecisionRevision
            // jeton DEĞİL (jeton UpdatedAt).
            b.Property(m => m.Decision).HasConversion<string>().HasMaxLength(24)
                .HasDefaultValue(PaymentMatchDecision.None).ValueGeneratedNever().IsRequired();
            b.Property(m => m.AskReasons).HasMaxLength(BankAskReasons.MaxLength);
            b.Property(m => m.DecidedVia).HasConversion<string>().HasMaxLength(16);
            b.Property(m => m.DismissReason).HasConversion<string>().HasMaxLength(24);
            b.Property(m => m.DismissNote).HasMaxLength(300);
            b.HasIndex(m => new { m.LicenseId, m.Decision });
        });

        mb.Entity<CustomerIbanMemory>(b =>
        {
            b.HasKey(m => m.Id);
            b.HasOne(m => m.License).WithMany().HasForeignKey(m => m.LicenseId).OnDelete(DeleteBehavior.Cascade);
            // Bir IBAN birden çok müşteriye bağlanabilir (spec 2026-10-10 §2.5); tekil olan bu geniş indekstir. Dar tekil
            // (LicenseId, IbanHash) BankSharedIbanS3b göçüyle düştü.
            b.HasIndex(m => new { m.LicenseId, m.IbanHash, m.WpfCustomerId }).IsUnique();
            b.HasIndex(m => new { m.LicenseId, m.WpfCustomerId });
            b.Property(m => m.IbanHash).HasMaxLength(64).IsRequired();
            b.Property(m => m.IbanMasked).HasMaxLength(40).IsRequired();
            b.Property(m => m.LearnedFrom).HasConversion<string>().HasMaxLength(16).IsRequired();
            // BankTransaction'daki hash kısıtının aynısı: ham IBAN hafızaya yazılamaz.
            b.ToTable(tb => tb.HasCheckConstraint("CK_CustomerIbanMemories_IbanHash_Hex64",
                "LEN([IbanHash]) = 64 AND [IbanHash] NOT LIKE '%[^0-9a-f]%'"));
        });

        mb.Entity<PaymentMatchGap>(b =>
        {
            b.HasKey(g => g.Id);
            b.HasOne(g => g.License).WithMany().HasForeignKey(g => g.LicenseId).OnDelete(DeleteBehavior.Cascade);
            // Ödeme başına tek boşluk kaydı.
            b.HasIndex(g => g.PaymentId).IsUnique();
            b.Property(g => g.Reason).HasConversion<string>().HasMaxLength(24).IsRequired();
        });

        // Havale kararının denetim satırı (spec 2026-10-10 §2.6). Öbür bağlar FK'SIZ: hareket 180. günde silinir, olay kalır.
        mb.Entity<BankDecisionEvent>(b =>
        {
            b.HasKey(e => e.Id);
            b.HasOne(e => e.License).WithMany().HasForeignKey(e => e.LicenseId).OnDelete(DeleteBehavior.Cascade);
            b.Property(e => e.ActorKind).HasConversion<string>().HasMaxLength(16).IsRequired();
            b.Property(e => e.Surface).HasConversion<string>().HasMaxLength(16).IsRequired();
            b.Property(e => e.Action).HasMaxLength(32).IsRequired();
            b.Property(e => e.ReasonCode).HasMaxLength(32);
            b.Property(e => e.AskReasons).HasMaxLength(BankAskReasons.MaxLength);
            b.HasIndex(e => new { e.LicenseId, e.CreatedAt });
            b.HasIndex(e => new { e.LicenseId, e.TxId }).HasFilter("[TxId] IS NOT NULL");
            b.HasIndex(e => e.PaymentId).HasFilter("[PaymentId] IS NOT NULL");
            b.HasIndex(e => e.RelatedPaymentId).HasFilter("[RelatedPaymentId] IS NOT NULL");
            // Tekil DEĞİL: hakem satır jetonudur, bir istek birden çok olay yazabilir.
            b.HasIndex(e => new { e.LicenseId, e.RequestId }).HasFilter("[RequestId] IS NOT NULL");
        });

        // IBAN'ın karar durumu (spec 2026-10-10 §2.5).
        mb.Entity<BankIbanState>(b =>
        {
            b.HasKey(s => s.Id);
            b.HasOne(s => s.License).WithMany().HasForeignKey(s => s.LicenseId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(s => new { s.LicenseId, s.IbanHash }).IsUnique();
            // 12 ay saklaması (S4) lisanstan bağımsız, son havaleye göre arar.
            b.HasIndex(s => s.LastTransferAt);
            b.Property(s => s.IbanHash).HasMaxLength(64).IsRequired();
            // Jetonu SaveChanges merkezî damgalar (StampBankIbanStateVersions).
            b.Property(s => s.UpdatedAt).IsConcurrencyToken();
            // BankTransaction'daki hash kısıtının aynısı.
            b.ToTable(tb => tb.HasCheckConstraint("CK_BankIbanStates_IbanHash_Hex64",
                "LEN([IbanHash]) = 64 AND [IbanHash] NOT LIKE '%[^0-9a-f]%'"));
        });

        // Besleme bekçisinin kalıcı tekilleştirmesi (spec 2026-10-10 §14 "Gözlem", S3c): lisans × neden başına son gönderim.
        // FK'nın indeksi birincil anahtarın önüdür (LicenseId), ayrı indeks yok.
        mb.Entity<BankFeedAlert>(b =>
        {
            b.ToTable("BankFeedAlerts");
            b.HasKey(a => new { a.LicenseId, a.Reason });
            b.HasOne(a => a.License).WithMany().HasForeignKey(a => a.LicenseId).OnDelete(DeleteBehavior.Cascade);
            b.Property(a => a.Reason).HasConversion<string>().HasMaxLength(16);
        });

        // Ödeme tahsisi (spec 2026-10-10 §2.2) ve kargo adımı (§4.6.3). Lisansa Payments üzerinden kaskadlanırlar (ödemesiz tahsis
        // hariç: onu yayıncı silmesi, AdminCustomersController.Purge, açıkça siler); Licenses'a FK BİLEREK yok (ikinci kaskad
        // yolu, 1785). İstek, sipariş ve dosya bağları da FK'SIZ.
        mb.Entity<PaymentExpectationAllocation>(b =>
        {
            b.HasKey(a => a.Id);
            // Cascade AÇIKÇA: isteğe bağlı FK'nın varsayılanı ClientSetNull'dır, yayıncı silmesi 547 alırdı.
            b.HasOne(a => a.Payment).WithMany().HasForeignKey(a => a.PaymentId).OnDelete(DeleteBehavior.Cascade);
            b.Property(a => a.Kind).HasConversion<string>().HasMaxLength(16).IsRequired();
            b.Property(a => a.Amount).HasPrecision(18, 2);
            // Geri alma jetonu: aynı tahsisi geri alan iki yol satırda çarpışır (özgün değer boş, kazanan doldurur).
            b.Property(a => a.ReversedAt).IsConcurrencyToken();
            b.HasIndex(a => new { a.LicenseId, a.ExpectationId });
            b.ToTable(tb => tb.HasCheckConstraint("CK_PaymentExpectationAllocations_Kind_Payment",
                "([Kind] = N'Payment' AND [PaymentId] IS NOT NULL) OR ([Kind] <> N'Payment' AND [PaymentId] IS NULL)"));
        });

        mb.Entity<PaymentShipmentStep>(b =>
        {
            b.HasKey(s => s.Id);
            b.HasOne(s => s.Payment).WithMany().HasForeignKey(s => s.PaymentId).OnDelete(DeleteBehavior.Cascade);
            b.Property(s => s.CustomerKey).HasMaxLength(64).IsRequired().UseCollation("Latin1_General_100_BIN2");
            b.Property(s => s.State).HasConversion<string>().HasMaxLength(24).IsRequired();
            b.Property(s => s.Reason).HasConversion<string>().HasMaxLength(24);
            b.Property(s => s.Decision).HasConversion<string>().HasMaxLength(16);
            b.Property(s => s.Version).IsConcurrencyToken();
            // Ödeme × müşteri satırı başına tek açık adım. Kapanan ve çözülen engellemez: geri alınan dekont, bağı henüz
            // çözülmemişken de aynı ödemeyle yeniden onaylanabilir.
            b.HasIndex(s => new { s.PaymentId, s.CustomerKey })
                .IsUnique()
                .HasFilter("[State] <> N'Closed' AND [State] <> N'Reverting'")
                .HasDatabaseName("UX_PaymentShipmentSteps_Open");
            // Üstteki filtreli indeks EF'in FK indeksini bastırır; kaskad ve geri alma PaymentId ile arar.
            b.HasIndex(s => s.PaymentId);
            // Koşucunun taradığı adımlar.
            b.HasIndex(s => s.NextAttemptAt)
                .HasFilter("[State] IN (N'Waiting', N'Reverting')")
                .HasDatabaseName("IX_PaymentShipmentSteps_Due");
            b.HasIndex(s => new { s.LicenseId, s.State });
        });

        mb.Entity<PaymentShipmentStepOrder>(b =>
        {
            b.HasKey(o => new { o.StepId, o.OrderId });
            b.HasOne(o => o.Step).WithMany(s => s.Orders).HasForeignKey(o => o.StepId).OnDelete(DeleteBehavior.Cascade);
            b.Property(o => o.PriceAtApproval).HasPrecision(18, 2);
            b.HasIndex(o => new { o.LicenseId, o.OrderId });
            // Düz bool, HasDefaultValue YOK (S2a'nın PaymentMatch.SupportedByIbanMemory'si gibi): NOT NULL DEFAULT 0'ı
            // BankShippingStepsS3d göçünün AddColumn'u verir, yalnız sütunu bilmeyen (geri alınan) imajın INSERT'i için; yeni
            // kod değeri her INSERT'te yazar. EnsureCreated'ın kurduğu şemada DEFAULT yoktur: ham SQL sütunu vermeli.
            b.Property(o => o.Excluded);
        });

        // Kalıcı imha kaydı (Silme Yönetmeliği md. 7/3). Lisansa FK BİLEREK yok: lisans silinse de kayıt yaşar.
        mb.Entity<DataDestructionRecord>(b =>
        {
            b.HasKey(r => r.Id);
            b.Property(r => r.Target).HasMaxLength(100).IsRequired();
            b.Property(r => r.Action).HasMaxLength(16).IsRequired();
            b.Property(r => r.Criterion).HasMaxLength(100).IsRequired();
            b.Property(r => r.Trigger).HasMaxLength(32).IsRequired();
            b.Property(r => r.Actor).HasMaxLength(256).IsRequired();
            b.HasIndex(r => r.OccurredAt);
            b.HasIndex(r => r.LicenseId);
            b.HasIndex(r => r.SubjectId);
            // İmha özetinin sorgusu (DigestedAt IS NULL): tablo hiç budanmaz, gönderilmemiş satır ise birkaç düzinedir.
            // Adlı dizin: aynı sütundaki adsız dizinden AYRI bir dizin olarak kurulur.
            b.HasIndex(r => r.OccurredAt, "IX_DataDestructionRecords_Undigested").HasFilter("[DigestedAt] IS NULL");
        });

        // IBAN ile banka veri talebi (KVKK K-7). Lisansa FK BİLEREK yok: talebin belgesi lisans silinse de yaşar. Özet yalnız 64
        // hex (diğer banka tablolarının kısıtı): ham IBAN'ı buraya yazan bir kod yolu DB'de patlar.
        mb.Entity<BankSubjectRequest>(b =>
        {
            b.HasKey(r => r.Id);
            b.Property(r => r.Kind).HasConversion<string>().HasMaxLength(16).IsRequired();
            b.Property(r => r.IbanHash).HasMaxLength(64);
            b.Property(r => r.IbanMasked).HasMaxLength(40).IsRequired();
            b.Property(r => r.Verification).HasConversion<string>().HasMaxLength(40).IsRequired();
            b.Property(r => r.VerifiedBy).HasMaxLength(256);
            b.Property(r => r.CreatedBy).HasMaxLength(256).IsRequired();
            b.Property(r => r.ClosedBy).HasMaxLength(256);
            b.Property(r => r.Resolution).HasConversion<string>().HasMaxLength(32).IsRequired();
            b.Property(r => r.Outcome).HasMaxLength(500);
            // Talep bir kez kapanır (UPDATE ... WHERE ClosedAt IS NULL): aynı anda iki silme ya da kapatma ikinci kez sonuç ve imha
            // kaydı yazmaz (BankSubjectRequestService çakışmayı ClosedMessage'a çevirir). Şema değişmez.
            b.Property(r => r.ClosedAt).IsConcurrencyToken();
            b.HasIndex(r => new { r.ClosedAt, r.DueAt });
            b.HasIndex(r => r.LicenseId);
            b.ToTable(tb => tb.HasCheckConstraint("CK_BankSubjectRequests_IbanHash_Hex64",
                "LEN([IbanHash]) = 64 AND [IbanHash] NOT LIKE '%[^0-9a-f]%'"));
        });

        // Obifin kopyasının yazılı silme teyidi (KVKK Ö-9). Lisansa ve bağlantıya FK BİLEREK yok: kayıt ikisinden de uzun yaşar.
        mb.Entity<ObifinCopyDeletion>(b =>
        {
            b.HasKey(d => d.Id);
            b.Property(d => d.RequestedBy).HasMaxLength(256).IsRequired();
            b.Property(d => d.ConfirmedBy).HasMaxLength(256);
            b.Property(d => d.ManualAction).HasMaxLength(ObifinCopyDeletion.ManualActionMaxLength);
            // Çift tık / iki yönetici: ikinci "Teyit alındı" ilkinin üstüne yazıp ikinci imha kaydını açmasın (UPDATE ... WHERE
            // ConfirmedAt IS NULL; BankConnectionTerminator.ConfirmObifinCopyDeletedAsync çakışmayı AlreadyConfirmedMessage'a çevirir).
            b.Property(d => d.ConfirmedAt).IsConcurrencyToken();
            b.HasIndex(d => d.LicenseId);
            // Hatırlatma ve sayfa sorgusu (ConfirmedAt IS NULL): bekleyen satır birkaç tanedir.
            b.HasIndex(d => d.RequestedAt, "IX_ObifinCopyDeletions_Pending").HasFilter("[ConfirmedAt] IS NULL");
        });

        mb.Entity<NetgsmDeparture>(b =>
        {
            b.HasKey(d => d.Id);
            // LicenseId bilinçli FK'sız — IysConsentEvent'teki kararın aynısı: lisans
            // KVKK ile silinse bile 3 yıllık imha randevusu yaşamalı.
            // null = markasız dönem (lisansa bağlı ispat; bkz. NetgsmDeparture.BrandCode).
            b.Property(d => d.BrandCode).HasMaxLength(16);
            b.HasIndex(d => new { d.PurgedAt, d.DepartedAt });
            b.HasIndex(d => d.BrandCode);
        });

        mb.Entity<InstagramAccount>(b =>
        {
            b.HasKey(a => a.Id);
            b.HasOne(a => a.License).WithMany().HasForeignKey(a => a.LicenseId)
             .OnDelete(DeleteBehavior.Cascade);
            b.Property(a => a.PageId).HasMaxLength(64).IsRequired();
            b.Property(a => a.IgUserId).HasMaxLength(64).IsRequired();
            b.Property(a => a.IgUsername).HasMaxLength(128).IsRequired();
            b.Property(a => a.PageTokenProtected).HasMaxLength(4000).IsRequired();
            b.Property(a => a.Status).HasMaxLength(16).IsRequired();
            b.Property(a => a.LastError).HasMaxLength(1024);
            // Webhook yönlendirmesi bu alandan tenant bulur → global unique.
            b.HasIndex(a => a.IgUserId).IsUnique();
            b.HasIndex(a => a.LicenseId);
        });

        mb.Entity<WaConversation>(b =>
        {
            b.HasKey(c => c.Id);
            b.HasOne(c => c.License).WithMany().HasForeignKey(c => c.LicenseId)
             .OnDelete(DeleteBehavior.Cascade);
            b.Property(c => c.CustomerPhone).HasMaxLength(20).IsRequired();
            b.Property(c => c.ProfileName).HasMaxLength(200);
            b.Property(c => c.PhoneNumberId).HasMaxLength(64).IsRequired();
            b.Property(c => c.Status).HasMaxLength(16).IsRequired();
            b.HasIndex(c => new { c.LicenseId, c.CustomerPhone }).IsUnique();
            b.HasIndex(c => new { c.LicenseId, c.LastMessageAt });
        });

        mb.Entity<WaMarketingPreference>(b =>
        {
            b.HasKey(p => p.Id);
            b.HasOne(p => p.License).WithMany().HasForeignKey(p => p.LicenseId)
             .OnDelete(DeleteBehavior.Cascade);
            b.Property(p => p.CustomerPhone).HasMaxLength(20);
            // BSUID 23 karakter geliyor; Meta biçimi büyütürse diye pay bırakıldı.
            b.Property(p => p.BsuId).HasMaxLength(64);
            b.Property(p => p.Category).HasMaxLength(64).IsRequired();
            b.Property(p => p.Preference).HasMaxLength(16).IsRequired();
            b.Property(p => p.Source).HasMaxLength(32).IsRequired();

            // İki FİLTRELİ tekil indeks, tek birleşik indeks değil: kimliklerin
            // ikisi de null olabildiği için birleşik indeks NULL'ları ayrı satır
            // sayar ve aynı müşteri için sınırsız kopya birikirdi.
            b.HasIndex(p => new { p.LicenseId, p.Category, p.CustomerPhone })
             .IsUnique().HasFilter("[CustomerPhone] IS NOT NULL");
            b.HasIndex(p => new { p.LicenseId, p.Category, p.BsuId })
             .IsUnique().HasFilter("[BsuId] IS NOT NULL");
        });

        mb.Entity<WaDroppedInbound>(b =>
        {
            b.HasKey(d => d.Id);
            b.HasOne(d => d.License).WithMany().HasForeignKey(d => d.LicenseId)
             .OnDelete(DeleteBehavior.Cascade);
            b.Property(d => d.BsuId).HasMaxLength(64).IsRequired();
            b.Property(d => d.PhoneNumberId).HasMaxLength(32).IsRequired();

            // Müşteri başına tek satır: sayaç, mesaj defteri değil.
            b.HasIndex(d => new { d.LicenseId, d.BsuId }).IsUnique();
        });

        mb.Entity<WaMessage>(b =>
        {
            b.HasKey(m => m.Id);
            b.HasOne(m => m.Conversation).WithMany().HasForeignKey(m => m.ConversationId)
             .OnDelete(DeleteBehavior.Cascade);
            b.Property(m => m.WamId).HasMaxLength(128).IsRequired();
            b.Property(m => m.Direction).HasMaxLength(8).IsRequired();
            b.Property(m => m.Origin).HasMaxLength(16);
            b.Property(m => m.Type).HasMaxLength(24).IsRequired();
            b.Property(m => m.Body).HasMaxLength(8000);
            b.Property(m => m.MediaR2Key).HasMaxLength(500);
            b.Property(m => m.MediaMimeType).HasMaxLength(120);
            b.Property(m => m.TemplateName).HasMaxLength(200);
            b.Property(m => m.Status).HasMaxLength(16).IsRequired();
            b.Property(m => m.ErrorCode).HasMaxLength(32);
            b.Property(m => m.ErrorMessage).HasMaxLength(1000);
            // Webhook "at least once" teslim eder → tekrar gelen olay yazılamaz.
            b.HasIndex(m => m.WamId).IsUnique();
            b.HasIndex(m => new { m.ConversationId, m.Timestamp });
            b.HasIndex(m => new { m.LicenseId, m.Timestamp });
        });

        mb.Entity<WaSendAttempt>(b =>
        {
            b.HasKey(a => a.Id);
            b.HasOne(a => a.License).WithMany().HasForeignKey(a => a.LicenseId)
             .OnDelete(DeleteBehavior.Cascade);
            // Status + StartedAt eşzamanlılık belirteci: bayat rezervasyonun
            // DEVRALINMASINI koşullu hale getiriyor. İki yeniden-deneme aynı
            // bayat satırı okuyup ikisi de devralabiliyordu; PK yalnız yeni
            // EKLEME yarışını kapatıyor, devralma UPDATE'ini değil. Sonuç aynı
            // faturalı mesajın müşteriye iki kez gitmesiydi.
            //
            // İkisi birden gerekli, tek başına ikisi de yetmiyor:
            //   • Yalnız StartedAt olsaydı, iki dakikayı aşan bir gönderim tam
            //     devralma anında sonucunu yazsa (Status pending→done, StartedAt
            //     DEĞİŞMEZ) devralan yine kazanır ve ikinci mesajı gönderirdi.
            //   • Yalnız Status olsaydı, iki devralma da pending→pending yazdığı
            //     için ikisi de kazanırdı.
            b.Property(a => a.Status).HasMaxLength(16).IsRequired().IsConcurrencyToken();
            b.Property(a => a.StartedAt).IsConcurrencyToken();
            b.Property(a => a.ErrorCode).HasMaxLength(32);
            b.Property(a => a.ErrorMessage).HasMaxLength(1000);
            b.HasIndex(a => a.StartedAt);
        });

        mb.Entity<WaLabel>(b =>
        {
            b.HasKey(l => l.Id);
            b.HasOne(l => l.License).WithMany().HasForeignKey(l => l.LicenseId)
             .OnDelete(DeleteBehavior.Cascade);
            b.Property(l => l.Name).HasMaxLength(40).IsRequired();
            b.Property(l => l.Color).HasMaxLength(9).IsRequired();
            // Aynı ada iki etiket, panelde ayırt edilemez bir liste demek.
            b.HasIndex(l => new { l.LicenseId, l.Name }).IsUnique();
        });

        mb.Entity<WaLabelRule>(b =>
        {
            b.HasKey(r => r.Id);
            b.HasOne(r => r.License).WithMany().HasForeignKey(r => r.LicenseId)
             .OnDelete(DeleteBehavior.Cascade);
            // NoAction: License silinirken kural satırı zaten License cascade'i
            // ile gidiyor. Buradan da cascade verilseydi SQL Server iki yol
            // görüp şemayı reddederdi. Etiket silmede temizlik controller'da.
            b.HasOne(r => r.WaLabel).WithMany().HasForeignKey(r => r.WaLabelId)
             .OnDelete(DeleteBehavior.NoAction);
            b.Property(r => r.EventKey).HasConversion<int>();
            // Bir olay en fazla bir etiket üretir.
            b.HasIndex(r => new { r.LicenseId, r.EventKey }).IsUnique();
        });

        mb.Entity<WaConversationLabel>(b =>
        {
            b.HasKey(cl => cl.Id);
            b.HasOne(cl => cl.License).WithMany().HasForeignKey(cl => cl.LicenseId)
             .OnDelete(DeleteBehavior.Cascade);
            b.HasOne(cl => cl.Conversation).WithMany().HasForeignKey(cl => cl.ConversationId)
             .OnDelete(DeleteBehavior.NoAction);
            b.HasOne(cl => cl.WaLabel).WithMany().HasForeignKey(cl => cl.WaLabelId)
             .OnDelete(DeleteBehavior.NoAction);
            b.Property(cl => cl.Source).HasMaxLength(8).IsRequired();
            // Kural iki kez tetiklenirse (webhook tekrarı, çift onay) sohbette
            // aynı etiket iki kez görünmesin.
            b.HasIndex(cl => new { cl.ConversationId, cl.WaLabelId }).IsUnique();
            b.HasIndex(cl => new { cl.LicenseId, cl.WaLabelId });
        });

        mb.Entity<WaDekontExtraction>(b =>
        {
            // PK = FK: bir mesajın en fazla bir ayrıştırması olur.
            b.HasKey(d => d.WaMessageId);
            b.HasOne(d => d.WaMessage).WithOne().HasForeignKey<WaDekontExtraction>(d => d.WaMessageId)
             .OnDelete(DeleteBehavior.Cascade);
            b.Property(d => d.PayerName).HasMaxLength(200);
            b.Property(d => d.Amount).HasPrecision(18, 2);
            b.Property(d => d.ReferansNo).HasMaxLength(100);
            b.Property(d => d.PdfHash).HasMaxLength(64).IsRequired();
            b.Property(d => d.ParserConfidence).HasMaxLength(16).IsRequired();
            b.HasIndex(d => d.LicenseId);
        });

        mb.Entity<Category>(b =>
        {
            b.HasKey(c => c.Id);
            // Uzunluklar CatalogLimits'ten: aynı sabitleri istek DTO'ları da
            // okuyor, böylece doğrulama ile şema ayrışamıyor.
            b.Property(c => c.Name).HasMaxLength(CatalogLimits.CategoryName).IsRequired();
            b.Property(c => c.Path).HasMaxLength(CatalogLimits.CategoryPath).IsRequired();
            b.HasOne(c => c.License).WithMany()
                .HasForeignKey(c => c.LicenseId).OnDelete(DeleteBehavior.Cascade);
            // Restrict: alt kategorisi olan kategori silinemesin, controller 409
            // dönsün. Cascade olsaydı tek DELETE koca ağacı sessizce uçururdu.
            b.HasOne(c => c.ParentCategory).WithMany()
                .HasForeignKey(c => c.ParentCategoryId).OnDelete(DeleteBehavior.Restrict);
            b.HasIndex(c => new { c.LicenseId, c.Path });
            b.HasIndex(c => new { c.LicenseId, c.ParentCategoryId, c.SortOrder });
        });

        mb.Entity<Product>(b =>
        {
            b.HasKey(p => p.Id);
            b.Property(p => p.Code).HasMaxLength(CatalogLimits.ProductCode).IsRequired();
            b.Property(p => p.Name).HasMaxLength(CatalogLimits.ProductName).IsRequired();
            b.Property(p => p.ShelfLocation).HasMaxLength(CatalogLimits.ShelfLocation);
            // NameSearch'e BİLEREK indeks konmuyor: arama `Contains` yapıyor,
            // yani SQL'de `LIKE '%…%'` — önden joker olduğu için hiçbir B-tree
            // indeksi taranamaz. İşe yaramayan indeks yalnız yazma maliyeti ve
            // disk getirir. Gerçek çözüm tam metin arama; Faz 1a kapsamı dışı.
            b.Property(p => p.NameSearch).HasMaxLength(CatalogLimits.NameSearch).IsRequired();
            b.Property(p => p.DefaultPrice).HasPrecision(18, 2);
            b.Property(p => p.Cost).HasPrecision(18, 2);
            b.Property(p => p.Axis1Name).HasMaxLength(CatalogLimits.AxisName);
            b.Property(p => p.Axis2Name).HasMaxLength(CatalogLimits.AxisName);
            b.Property(p => p.Axis1Role).HasConversion<int>();
            b.Property(p => p.Axis2Role).HasConversion<int>();
            b.HasOne(p => p.License).WithMany()
                .HasForeignKey(p => p.LicenseId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne(p => p.Category).WithMany()
                .HasForeignKey(p => p.CategoryId).OnDelete(DeleteBehavior.Restrict);
            // Ürün kodu LİSANS BAŞINA benzersiz — her yayıncının kendi A1'i olur.
            b.HasIndex(p => new { p.LicenseId, p.Code }).IsUnique();
            b.HasIndex(p => new { p.LicenseId, p.IsArchived, p.UpdatedAt });
        });

        mb.Entity<ProductVariant>(b =>
        {
            b.HasKey(v => v.Id);
            b.Property(v => v.Axis1Value).HasMaxLength(CatalogLimits.AxisValue);
            b.Property(v => v.Axis2Value).HasMaxLength(CatalogLimits.AxisValue);
            b.Property(v => v.Barcode).HasMaxLength(CatalogLimits.Barcode).IsRequired();
            b.Property(v => v.Axis1ValueNorm).HasMaxLength(CatalogLimits.AxisValue).IsRequired();
            b.Property(v => v.Axis2ValueNorm).HasMaxLength(CatalogLimits.AxisValue).IsRequired();
            b.HasOne(v => v.Product).WithMany(p => p.Variants)
                .HasForeignKey(v => v.ProductId).OnDelete(DeleteBehavior.Cascade);

            // Varyantın kimliği eksen değerleri; kod DEĞİL. Kod üstündeki eski
            // indeks ("Kırmızı" ve "Kırmızılı" ikisi de KIRM) yapay çakışma
            // üretiyordu — o 409 bu indeksle birlikte ortadan kalkıyor.
            b.HasIndex(v => new { v.ProductId, v.Axis1ValueNorm, v.Axis2ValueNorm })
                .IsUnique();

            // Son savunma hattı. İlk savunma controller'daki ön kontrol; bu indeks
            // yarışta kaybedenin 500 yerine 409 almasını sağlıyor.
            // DİKKAT: EF InMemory benzersiz indeksi ZORLAMIYOR — bu kuralı testler
            // ancak model metadata'sı üzerinden doğrulayabilir.
            b.HasIndex(v => new { v.LicenseId, v.Barcode }).IsUnique();
        });

        mb.Entity<ProductBroadcastCode>(b =>
        {
            b.HasKey(x => x.Id);
            b.Property(x => x.SellerAxisValue).HasMaxLength(CatalogLimits.AxisValue);
            b.Property(x => x.Code).HasMaxLength(CatalogLimits.BroadcastCode).IsRequired();
            b.Property(x => x.CodeNormalized).HasMaxLength(CatalogLimits.BroadcastCode).IsRequired();

            b.HasOne(x => x.Product).WithMany(p => p.BroadcastCodes)
                .HasForeignKey(x => x.ProductId).OnDelete(DeleteBehavior.Cascade);

            // Lisans başına KALICI benzersizlik: kod emekliye ayrılsa da satır
            // durduğu için indeks kodu rezerve tutmaya devam eder.
            b.HasIndex(x => new { x.LicenseId, x.CodeNormalized }).IsUnique();

            // "Bu ürünün kodları, en yenisi önce" — yayın kodu ucunun GET'i ve
            // WPF katalog çekmesi bu sırayı istiyor. Baştaki kolonun ProductId
            // olması ayrıca FK'nin kendi indeksi işini görür: ürün silinince
            // cascade DELETE seek yapar. Kardeşler de aynı kalıpta
            // (ProductVariant: (ProductId, …), ProductPhoto: (ProductId, SortOrder)).
            // LicenseId kiracı filtresi olarak sorguda kalıntı predicate kalır.
            b.HasIndex(x => new { x.ProductId, x.CreatedAt });
        });

        mb.Entity<ProductTargetBarcode>(b =>
        {
            b.HasKey(x => x.Id);
            // Anahtarın iki metin sütunu BIN2: varsayılan harf duyarsız harmanlama "Renk" ile "renk"i aynı anahtar
            // sayar; uyuyan satır yeni satırı kalıcı 409'la engellerdi. Bellekteki ordinal kural ile indeks aynı
            // eşitliği kullanır. Bu sütunlar SQL'de başka bir sütunla karşılaştırılmaz (harman çakışması doğmaz).
            b.Property(x => x.SellerAxisName).HasMaxLength(CatalogLimits.AxisName).IsRequired()
                .UseCollation("Latin1_General_100_BIN2");
            b.Property(x => x.SellerAxisValue).HasMaxLength(CatalogLimits.AxisValue);
            b.Property(x => x.SellerAxisValueNorm).HasMaxLength(CatalogLimits.AxisValue).IsRequired()
                .UseCollation("Latin1_General_100_BIN2");
            b.Property(x => x.Barcode).HasMaxLength(CatalogLimits.Barcode).IsRequired();

            b.HasOne(x => x.Product).WithMany(p => p.TargetBarcodes)
                .HasForeignKey(x => x.ProductId).OnDelete(DeleteBehavior.Cascade);

            // Numara lisans içinde tekil (beden barkoduyla çakışmayı ayırıcı ve bekçi kapatır). Hedef başına tek
            // satır; baştaki ProductId FK'nin indeksi işini de görür. Üç sütun da NOT NULL: indeks süzgeçsiz.
            // Adlar varlıkta sabit; çakışma sınıflandırması aynı sabiti okur.
            b.HasIndex(x => new { x.LicenseId, x.Barcode }).IsUnique()
                .HasDatabaseName(ProductTargetBarcode.BarcodeIndex);
            b.HasIndex(x => new { x.ProductId, x.SellerAxisName, x.SellerAxisValueNorm }).IsUnique()
                .HasDatabaseName(ProductTargetBarcode.TargetIndex);
        });

        mb.Entity<ProductPhoto>(b =>
        {
            b.HasKey(p => p.Id);
            b.Property(p => p.ObjectKey).HasMaxLength(CatalogLimits.PhotoObjectKey).IsRequired();
            b.Property(p => p.ContentType).HasMaxLength(CatalogLimits.PhotoContentType).IsRequired();
            b.HasOne(p => p.Product).WithMany(pr => pr.Photos)
                .HasForeignKey(p => p.ProductId).OnDelete(DeleteBehavior.Cascade);
            b.HasIndex(p => new { p.ProductId, p.SortOrder });
            // Yetim temizleme işi kovadaki anahtarı DB'de arıyor; anahtarın
            // benzersizliği o karşılaştırmanın ön şartı.
            b.HasIndex(p => p.ObjectKey).IsUnique();
        });

        mb.Entity<BarcodeCounter>(b =>
        {
            b.HasKey(c => c.LicenseId);
            // LicenseId çağıran tarafından verilen doğal anahtar — EF convention'ı
            // Guid PK'yi ValueGeneratedOnAdd sayıyor, biz kasıtlı olarak kapatıyoruz.
            b.Property(c => c.LicenseId).ValueGeneratedNever();
            // ValueGeneratedOnAddOrUpdate + IsConcurrencyToken: SQL Server'da
            // rowversion'a çevrilir, InMemory'de sessizce yok sayılır (testler
            // eşzamanlılık damgasını zaten sınayamıyor — bkz. sınıf XML doc'u).
            b.Property(c => c.RowVersion).IsRowVersion();
        });

        mb.Entity<StockMovement>(b =>
        {
            b.HasKey(m => m.Id);
            b.Property(m => m.Reason).HasConversion<int>();
            b.Property(m => m.Note).HasMaxLength(CatalogLimits.MovementNote);

            b.HasOne(m => m.License).WithMany()
                .HasForeignKey(m => m.LicenseId).OnDelete(DeleteBehavior.Cascade);

            // Restrict: hareketi olan ürün/varyant SİLİNEMEZ. Cascade olsaydı tek
            // bir yanlış tıklama defterin bir bölümünü sessizce yok ederdi.
            // Controller bunu 409 ile karşılıyor (bkz. Task 10) — kullanıcı
            // DbUpdateException/500 değil, Türkçe bir açıklama görüyor.
            b.HasOne(m => m.Product).WithMany()
                .HasForeignKey(m => m.ProductId).OnDelete(DeleteBehavior.Restrict);
            b.HasOne(m => m.ProductVariant).WithMany()
                .HasForeignKey(m => m.ProductVariantId).OnDelete(DeleteBehavior.Restrict);

            // Bakiye toplaması: WHERE LicenseId=… GROUP BY ProductId, ProductVariantId
            b.HasIndex(m => new { m.LicenseId, m.ProductId, m.ProductVariantId });
            // WPF çekme imleci: WHERE LicenseId=… AND CreatedAt > @since ORDER BY CreatedAt
            b.HasIndex(m => new { m.LicenseId, m.CreatedAt });
            // Satışlar, sayımlar ve kimliksiz eski girişler bu indekse girmez.
            b.HasIndex(m => new { m.LicenseId, m.RequestId })
                .HasDatabaseName(StockMovement.EntryRequestIndex)
                .IsUnique()
                .HasFilter("[RequestId] IS NOT NULL");
            // Mutabakat: WHERE LicenseId=… AND OrderId IN (…) — sipariş senkron
            // paketinin mevcut hareketlerini bulur. LicenseId anahtarda olmasa
            // her isabet için ana tabloya key lookup gerekirdi. Include'daki üç
            // sütun yaprakta durur. İade planı G12'den beri sorgu Reason'ı da
            // okur (iade ve fire hareketlerini ayırmak için); Reason Include'da
            // olmadığından her isabet satırı için ana tabloya key lookup yapılır.
            // Include'a eklemek bir göç ister. Yayın boyunca sürekli koşan sıcak
            // yol: WPF her sipariş güncellemesinde paketi yeniden gönderiyor ve
            // paket başına 200 sipariş id'sine kadar çıkabiliyor.
            b.HasIndex(m => new { m.LicenseId, m.OrderId })
                .IncludeProperties(m => new { m.ProductId, m.ProductVariantId, m.Quantity });
        });

        // İade paketi (iade planı 2026-12-16 G10). Anahtar lisans başına istemci kimliği: aynı lisansta ikinci kayıt
        // birincil anahtarda reddedilir. Lisansla kaskadla gider; diğer bağlar lisans sınırlı ve NoAction.
        mb.Entity<ReturnBatch>(b =>
        {
            b.HasKey(r => new { r.LicenseId, r.Id });
            b.HasOne<License>().WithMany()
                .HasForeignKey(r => r.LicenseId).OnDelete(DeleteBehavior.Cascade);
            b.Property(r => r.ShippingFee).HasPrecision(18, 2);
            b.Property(r => r.Original).HasPrecision(18, 2);
            b.Property(r => r.ReturnFee).HasPrecision(18, 2);
            b.Property(r => r.Credit).HasPrecision(18, 2);
            b.Property(r => r.MessageText).HasMaxLength(1000);
            b.Property(r => r.TemplateName).HasMaxLength(200);
            b.Property(r => r.TemplateLanguageCode).HasMaxLength(16);
            b.Property(r => r.SenderWabaId).HasMaxLength(64);
            b.Property(r => r.SenderPhoneNumberId).HasMaxLength(64);
            b.Property(r => r.ProviderMessageId).HasMaxLength(128);
            b.Property(r => r.MessageVersion).IsConcurrencyToken();
            // Alacağın tek hareketi aynı lisansta ve en çok bir pakette.
            b.HasOne<CustomerBalanceTransaction>().WithMany()
                .HasForeignKey(r => new { r.LicenseId, r.CreditTransactionId })
                .HasPrincipalKey(t => new { t.LicenseId, t.Id })
                .OnDelete(DeleteBehavior.NoAction);
            b.HasIndex(r => new { r.LicenseId, r.CreditTransactionId })
                .IsUnique()
                .HasFilter("[CreditTransactionId] IS NOT NULL");
        });

        // Bekleyen değişim notu (G10). Kaynak sipariş başına tek not; aynı varyanta ayrı siparişlerden birden çok not
        // olabilir. Paket ve kaynak bağı lisans sınırlı ve NoAction. Katalog bağı bilerek yok: hedef kayıt anındaki
        // değerleriyle saklanır, ürün silme ve pasifleştirme davranışı değişmez.
        mb.Entity<PendingExchange>(b =>
        {
            b.HasKey(p => new { p.LicenseId, p.Id });
            b.HasOne<License>().WithMany()
                .HasForeignKey(p => p.LicenseId).OnDelete(DeleteBehavior.Cascade);
            b.HasOne<ReturnBatch>().WithMany()
                .HasForeignKey(p => new { p.LicenseId, p.BatchId })
                .OnDelete(DeleteBehavior.NoAction);
            b.HasOne<Order>().WithMany()
                .HasForeignKey(p => new { p.LicenseId, p.SourceOrderId })
                .HasPrincipalKey(o => new { o.LicenseId, o.Id })
                .OnDelete(DeleteBehavior.NoAction);
            b.Property(p => p.Size).HasMaxLength(CatalogLimits.AxisValue);
            b.Property(p => p.Color).HasMaxLength(CatalogLimits.AxisValue);
            b.Property(p => p.Status).IsConcurrencyToken();
            b.HasIndex(p => new { p.LicenseId, p.SourceOrderId }).IsUnique();
            // Açık notlar (Open = 0): lisans altında (CreatedAt, Id) sayfalama ve varyant başına sayım. Kapanan notlar
            // indekste yok.
            b.HasIndex(p => new { p.LicenseId, p.CreatedAt, p.Id })
                .HasFilter("[Status] = 0")
                .HasDatabaseName("IX_PendingExchanges_Open_LicenseId_CreatedAt_Id");
            b.HasIndex(p => new { p.LicenseId, p.ProductId, p.ProductVariantId })
                .HasFilter("[Status] = 0")
                .HasDatabaseName("IX_PendingExchanges_Open_LicenseId_ProductId_ProductVariantId");
        });

        // Seed SKUs
        mb.Entity<Sku>().HasData(
            new Sku { Code = "STD", DisplayName = "Standard",
                      DefaultDurationDays = 365, DefaultActivationSlots = 1,
                      Description = "Tek cihaz, 1 yıl" },
            new Sku { Code = "PRO", DisplayName = "Professional",
                      DefaultDurationDays = 365, DefaultActivationSlots = 3,
                      Description = "3 cihaz, 1 yıl" });
    }
}
