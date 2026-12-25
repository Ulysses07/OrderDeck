using Hangfire;
using Hangfire.MemoryStorage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Bank.Expectations;
using OrderDeck.LicenseServer.Services.Bank.Shipping;
using OrderDeck.LicenseServer.Services.CustomerSync;
using OrderDeck.LicenseServer.Services.Payments;
using OrderDeck.LicenseServer.Services.Push;
using OrderDeck.LicenseServer.Services.Sync;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Services.WhatsApp;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>
/// Havale değerlendirmesinin servis grafiği, testler için tek yerde (S3a planı Görev 10): eşleştirici, bağdaştırıcı, beklenti
/// okuyucusu, izler, tahsis yazıcısı, ödeme kararı etkileri (S3b), havale okuyucusu ("Evet"in dekont adayları, S3b), kargo
/// koşucusunun commit sonrası tetiği (S3d planı Görev 7), <c>Shortage</c> izleyicisi (S3d planı Görev 9), karar servisi, yayıncıya
/// havale bildiricisi (S3c planı Görev 4), tarama ve dekont onayının bağdaştırma işi (S3b planı Görev 11:
/// iş karar servisine sorar). <see cref="Build"/> grafiği verilen bağlamla doğrudan kurar (üretimdeki gibi hepsi aynı kapsamlı bağlamı
/// paylaşır; günlükler boş); <see cref="AddTo"/> üretimin banka kayıtlarının değerlendirme için gereken kısmını DI'a ekler
/// (<c>Program.cs</c>'teki kayıtların aynısı). Kurucular değişince yalnız burası değişir.
/// </summary>
internal static class BankServiceGraph
{
    /// <summary>Grafiği <paramref name="db"/> ile kurar. Ayarlar verilmezse varsayılanlar: anahtarsız banka ayarı (hiçbir lisans
    /// <c>enabled</c> olmaz, gölge yol) ve alt sınırsız satış senkronu; push verilmezse kaydedici (gönderilen bildirim yalnız
    /// belleğe); tek push örneği hem ödeme kararı etkilerine hem bildiriciye gider. Hangfire istemcisi verilmezse kendi bellek
    /// deposuna yazan istemci (tetiğin kuyrukladığı iş koşmaz, sunucu yok).</summary>
    public static (PaymentMatcher Matcher, PaymentMatchReconciler Reconciler, BankPaymentDecisionService Decisions,
        BankMatchSweepJob Sweep, PaymentMatchReconcileJob Job, BankTransferReader Reader, BankTransferNotifier Notifier) Build(
        LicenseDbContext db, BankOptions? bank = null, SalesSyncOptions? sales = null, INotificationSender? push = null,
        IBackgroundJobClient? jobs = null)
    {
        var bankOptions = Options.Create(bank ?? new BankOptions());
        var sender = push ?? new RecordingNotificationSender();
        var matcher = new PaymentMatcher(db, bankOptions, NullLogger<PaymentMatcher>.Instance);
        var reconciler = new PaymentMatchReconciler(db, matcher, bankOptions, NullLogger<PaymentMatchReconciler>.Instance);
        var ids = new CustomerIdResolver(db);
        var traces = new BankPaymentTraces(db);
        var expectations = new PaymentExpectationReader(db, new PaymentPersonResolver(db, ids), ids, traces, bankOptions);
        var effects = new PaymentDecisionEffects(db, sender,
            new LabelRuleApplier(db, NullLogger<LabelRuleApplier>.Instance), NullLogger<PaymentDecisionEffects>.Instance);
        var reader = new BankTransferReader(db, matcher, traces, expectations, bankOptions, NullLogger<BankTransferReader>.Instance);
        var trigger = new ShippingStepTrigger(jobs ?? new BackgroundJobClient(new MemoryStorage()),
            NullLogger<ShippingStepTrigger>.Instance);
        var decisions = new BankPaymentDecisionService(db, reconciler, expectations, traces, new PaymentAllocationWriter(db), effects,
            reader, trigger, new ShortageTracker(db, expectations, ids, ThresholdPool(db, ids)), bankOptions,
            Options.Create(sales ?? new SalesSyncOptions()),
            NullLogger<BankPaymentDecisionService>.Instance);
        var notifier = new BankTransferNotifier(db, sender, bankOptions, NullLogger<BankTransferNotifier>.Instance);
        var sweep = new BankMatchSweepJob(db, reconciler, decisions, notifier, bankOptions, NullLogger<BankMatchSweepJob>.Instance);
        var job = new PaymentMatchReconcileJob(db, reconciler, decisions, NullLogger<PaymentMatchReconcileJob>.Instance);
        return (matcher, reconciler, decisions, sweep, job, reader, notifier);
    }

    /// <summary>Banka adımının eşik havuzu (birleşik müşteri spec'i 2026-12-21 §7.1), verilen bağlamla; kişi kapsamı varsayılan
    /// ayarla (açık) ya da verilen ayarla.</summary>
    public static PersonThresholdPool ThresholdPool(LicenseDbContext db, CustomerIdResolver ids,
        CustomerPersonScopeOptions? options = null)
    {
        var monitor = new FixedOptionsMonitor<CustomerPersonScopeOptions>(options ?? new CustomerPersonScopeOptions());
        return new(db, new PersonScopeReader(db, ids, monitor, NullLogger<PersonScopeReader>.Instance), monitor);
    }

    /// <summary>Üretimin değerlendirme kayıtları (kapsamlı; ayarlar bağlanmamış, çağıran <c>Configure</c> eder), tahsis yazıcısı, ödeme
    /// kararı etkileri ve havale okuyucusu dahil (S3b), kargo koşucusunun tetiği ve <c>Shortage</c> izleyicisi (S3d), yayıncıya havale
    /// bildiricisi (S3c). Bağlam ve günlük çağıranındır; etiket uygulayıcısı, push ve Hangfire istemcisi çağıran kaydetmediyse eklenir
    /// (push kaydedici, istemci kendi bellek deposuna yazar).</summary>
    public static IServiceCollection AddTo(IServiceCollection services)
    {
        services.AddOptions<BankOptions>();
        services.AddOptions<SalesSyncOptions>();
        services.AddScoped<CustomerIdResolver>();
        services.AddScoped<PaymentPersonResolver>();
        services.AddScoped<PaymentMatcher>();
        services.AddScoped<PaymentMatchReconciler>();
        services.AddScoped<BankPaymentTraces>();
        services.AddScoped<PaymentExpectationReader>();
        services.AddScoped<PaymentAllocationWriter>();
        services.TryAddScoped<LabelRuleApplier>();
        services.TryAddSingleton<INotificationSender>(new RecordingNotificationSender());
        services.AddScoped<PaymentDecisionEffects>();
        services.AddScoped<BankTransferReader>();
        services.TryAddSingleton<IBackgroundJobClient>(_ => new BackgroundJobClient(new MemoryStorage()));
        services.AddScoped<ShippingStepTrigger>();
        services.AddOptions<CustomerPersonScopeOptions>();
        services.TryAddScoped<PersonScopeReader>();
        services.AddScoped<PersonThresholdPool>();
        services.AddScoped<ShortageTracker>();
        services.AddScoped<BankPaymentDecisionService>();
        services.AddScoped<BankTransferNotifier>();
        services.AddScoped<BankMatchSweepJob>();
        return services;
    }

    /// <summary>Sabit değerli ayar izleyicisi (değişiklik bildirmez).</summary>
    private sealed class FixedOptionsMonitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
