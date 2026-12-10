using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OrderDeck.LicenseServer.Data;
using OrderDeck.LicenseServer.Domain.Bank;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>Çekim işinden gelen her yeni GELEN hareketi değerlendirmeye verir (<see cref="BankPaymentDecisionService.EvaluateAsync"/>,
/// yüzey <see cref="BankDecisionSurface.Sink"/>). Lisans <c>enabled</c> değilse ya da hareket <c>BankQuestionsSince</c>'ten eskiyse
/// bu bugünkü gölge yoldur: eşleştirici öneriyi yazar, sonra hareketle açık gap (hareketinden önce onaylanmış dekont) çözülmeye
/// çalışılır (<see cref="PaymentMatchReconciler.MatchAndResolveGapAsync"/>); <c>enabled</c>'da satır, karar ve olay tek kayıtta
/// yazılır (karar yolu). Hata çekimi düşürmez (hareket zaten kaydedildi; sink hareketi bir daha görmez). Gölgede öneri
/// yazılamadıysa son <see cref="BankMatchSweepJob.LookbackDays"/> gündeki hareketi saatlik telafi taraması
/// <see cref="BankMatchSweepJob"/> yeniden dener — daha eski bir hareket, ör. ilk geriye dönük çekimin başı, önerisiz kalır;
/// öneri yazılıp gap çözümü düştüyse tarama hareketi bir daha görmez, gap açık kalır ve ölçümde öyle görünür. Karar yolunda
/// yazılamayan (ya da vazgeçilen) hareket satırsız ya da <c>None</c> kalır, taramanın 1b'si onu süre sınırı olmadan yakalar.
/// <para><b>Kendi kapsamı.</b> Değerlendirme kaydederken bağlamının bekleyen TÜM değişikliklerini yazar. Çekim işinin bağlamında
/// koşsaydı işin izlediği bağlantının kaydedilmemiş alanlarını (imleç, hata) işin kimlik denetimini atlayarak yazar, öneri
/// satırları da işin izleyicisinde birikirdi (yoğun bir pencerede her DetectChanges büyürdü). Bu yüzden sink örneği —
/// çekim işinin kapsamında çözülür, yani bir çekim koşusu — ilk çağrıda TEK alt kapsam açar, karar servisini (ve onun
/// bağdaştırıcısını, eşleştiricisini), bağlamlarını oradan çözer ve koşu boyunca yeniden kullanır (eşleştiricinin lisans başına
/// aday önbelleği sıcak kalır). Her çağrıdan sonra alt bağlamın izleyicisi boşaltılır; alt kapsam sink ile birlikte, DI kapsamı
/// kapanınca kapanır. Hareket alt bağlama eklenmez: değerlendirme hareketi Id'siyle taze okur, izlemez.</para>
/// <para><b>Yayıncıya havale bildirimi</b> (S3c planı Karar 4). Değerlendirme commit edilmiş bir <c>Awaiting</c> döndürürse
/// (<see cref="BankEvaluationOutcome.Awaiting"/>) soru lisans başına sayılır (<see cref="NewAwaitingTally"/>); bildirim hareket
/// başına değil, çekim işinin bağlantı sonunda çağırdığı <see cref="FlushAsync"/>'te lisans başına tek gider
/// (<see cref="BankTransferNotifier"/>; çekim işi onu <c>finally</c>'den ve <see cref="CancellationToken.None"/> ile çağırır, sonraki
/// sayfanın hatası, kimlik değişimi, Obifin reddi ya da iptal commit'li soruların bildirimini düşürmez). Push karar işleminin
/// içinde gitmez. Sayım boşken (gölge yol, soru doğmadı) flush hiçbir şey çözmez.</para>
/// <para>Çekim işi sırayla, tek akıştan çağırır; eşzamanlı çağrı için tasarlanmadı.</para>
/// <para><see cref="OnNewIncomingAsync"/>'ten yalnız işin kendi iptali yukarı çıkar (<see cref="FlushAsync"/> hiç fırlatmaz).
/// Başka her hata (başka bir iptal, ör. komut zaman aşımı, dahil) hareket Id'si ve istisnayla loglanıp yutulur; açıklama, ad,
/// IBAN ya da tutar loglanmaz.</para></summary>
public sealed class MatchingBankTransactionSink : IBankTransactionSink, IAsyncDisposable, IDisposable
{
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<MatchingBankTransactionSink> _log;
    private AsyncServiceScope? _scope;
    private LicenseDbContext? _db;
    private BankPaymentDecisionService? _decisions;
    private bool _disposed;
    /// <summary>Bu bağlantının çekiminde yeni doğan (commit edilmiş) <c>Awaiting</c>'ler; <see cref="FlushAsync"/> boşaltır.</summary>
    private readonly NewAwaitingTally _tally = new();

    public MatchingBankTransactionSink(IServiceScopeFactory scopes, ILogger<MatchingBankTransactionSink> log)
    {
        _scopes = scopes; _log = log;
    }

    public async Task OnNewIncomingAsync(BankTransaction tx, CancellationToken ct)
    {
        try
        {
            try
            {
                // Awaiting yalnız commit edilmiş soruda döner (çakışmada GaveUp): sayılan soru kesin yazılmıştır.
                if (await Decisions().EvaluateAsync(tx, BankDecisionSurface.Sink, ct) == BankEvaluationOutcome.Awaiting)
                    _tally.Add(tx.LicenseId);
            }
            finally
            {
                // Satırlar koşu boyunca birikmesin; düşen bir çağrının izi de sıradaki harekete taşınmasın.
                _db?.ChangeTracker.Clear();
            }
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            _log.LogError(ex, "Değerlendirme düştü (hareket {TransactionId}); telafi taraması (bank-match-sweep) yeniden dener: gölgede "
                + "son {LookbackDays} gündeki hareketi, karar yolunda süre sınırı olmadan", tx.Id, BankMatchSweepJob.LookbackDays);
        }
    }

    /// <summary>Bağlantı sonu (<see cref="IBankTransactionSink.FlushAsync"/>): biriktirilen yeni soruları lisans başına bildirir
    /// (<see cref="BankTransferNotifier.NotifyNewAwaitingAsync"/>, sınıf özeti) ve sayımı boşaltır. Sayım boşsa ya da sink dispose
    /// edildiyse hiçbir şey çözülmez. Bildirici <see cref="Decisions"/>'ın alt kapsamından çözülür (değerlendirmeler commit edildi,
    /// izleyici boş). Çözüm düşerse Error günlüğü lisans başına sayıları ve istisnanın tür adını taşır (istisna nesnesi
    /// geçirilmez), sayım düşer; bildirici de hiç fırlatmadığı için bu yöntem fırlatmaz.</summary>
    public async Task FlushAsync(CancellationToken ct)
    {
        if (_tally.IsEmpty || _disposed || _scope is not { } scope) return;
        var counts = _tally.Drain();
        BankTransferNotifier notifier;
        try
        {
            notifier = scope.ServiceProvider.GetRequiredService<BankTransferNotifier>();
        }
        catch (Exception ex)
        {
            // İstisna nesnesi DEĞİL yalnız tür adı (BankTransferNotifier'ın günlük kuralı); sayılar kişisel veri taşımaz.
            _log.LogError("Bank transfer push failed: notifier not resolved (counts={Counts}, error={ErrorType})",
                string.Join(",", counts.Select(c => $"{c.Key}:{c.Value}")), ex.GetType().Name);
            return;
        }
        await notifier.NotifyNewAwaitingAsync(counts, ct);
    }

    /// <summary>Alt kapsamı ilk çağrıda açar. Çözümleme düşerse kapsam açık kalır ve sonraki çağrı AYNI kapsamda yeniden
    /// dener: kapsam başına tek açılış, sızıntı yok.</summary>
    private BankPaymentDecisionService Decisions()
    {
        if (_decisions is not null) return _decisions;
        ObjectDisposedException.ThrowIf(_disposed, this);
        _scope ??= _scopes.CreateAsyncScope();
        var sp = _scope.Value.ServiceProvider;
        _db = sp.GetRequiredService<LicenseDbContext>();
        _decisions = sp.GetRequiredService<BankPaymentDecisionService>();
        return _decisions;
    }

    public ValueTask DisposeAsync() => Release() is { } scope ? scope.DisposeAsync() : ValueTask.CompletedTask;

    public void Dispose() => Release()?.Dispose();

    private AsyncServiceScope? Release()
    {
        _disposed = true;
        var scope = _scope;
        _scope = null; _db = null; _decisions = null;
        return scope;
    }
}
