using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace OrderDeck.LicenseServer.Tests.TestHelpers;

/// <summary>
/// Tut-bırak desenli kilit yarışlarının bırakma anı yoklaması (gerçek SQL Server testleri; banka havalesi S3d kontrolcü eki d):
/// kilidi tutan bağlamın sıradaki commit'inden HEMEN ÖNCE bu veritabanında uygulama kilidinde bekleyen bir istek arar
/// (<see cref="AppLockWaiterProbe"/>) ve sonucu saklar (<see cref="StillWaiting"/>).
///
/// <para>Neden var: yarış testinin kancası kilidi tutan isteğin kaydında rakibi başlatır, kilitte beklediğini görür ve döner; kilit
/// kancanın dönüşünde değil, tutan işlemin commit'inde bırakılır (<c>@LockOwner = 'Transaction'</c>). Rakip arada kilit bekleme
/// sınırını (<c>SalesCommandLock.DefaultTimeout</c>) aşarsa zaman aşımı 409 <c>stale</c>'dir: komut hemen döner, <c>decide</c> ve
/// koşucu onu yeniden denenebilir sayar ve denemeleri tükenince kilit bırakılmadan döner. <c>decide</c>'ın bu 409 <c>stale</c>
/// gövdesi kilit altındaki yeniden okumanınkiyle aynıdır, komutunki aynı başlığı taşır: yalnız sonucu iddia eden test yanlış yoldan
/// da geçerdi. Commit'ten hemen önce rakip hâlâ bekliyorsa sonucu kilit bırakıldıktan sonra aldığı kilitten gelir. İlk denemesi zaman
/// aşımına uğrayıp sonraki denemesi bekleyen rakip de bekliyor görülür (yoklama bekleyeni sınıra dek arar): o denemenin sonucu da kilit
/// bırakıldıktan sonradır, doğru yoldandır. Kalan pencere yoklamanın bekleyeni gördüğü an ile commit arasıdır. Süre iddia
/// edilmez.</para>
///
/// <para>Tutan bağlamın kimliğiyle eşlenir: kanca gövdesi kaydedilmekte olan bağlamı verir (<see cref="Arm"/>); başka bağlamların
/// (rakip, testin kendi okuma ve yazımları) commit'i yoklamayı tetiklemez. Yoklama veritabanındaki her bekleyeni görür: bu testlerde
/// kilitte bekleyebilecek tek istek rakiptir (Hangfire sunucusu yok, commit sonrası tetik koşucu başlatmaz). Tek sefer: yeniden kurmak
/// önceki sonucu siler. Yalnız commit'le bırakan tutan içindir (bu testlerde tutan commit eder); geri alınan ya da hiç commit etmeyen
/// tutanda sonuç false kalır.</para>
/// </summary>
public sealed class LockReleaseProbe : DbTransactionInterceptor
{
    private DbContext? _holder;
    private Func<Task<bool>>? _probe;
    private volatile bool _stillWaiting;

    /// <summary>Son kurulan yoklamanın sonucu: tutan bağlam commit etmeden hemen önce bekleyen bir istek görüldüyse true; görülmediyse
    /// ya da tutan henüz commit etmediyse false.</summary>
    public bool StillWaiting => _stillWaiting;

    /// <summary><paramref name="holder"/>'ın sıradaki commit'inden hemen önce bekleyen arar (<paramref name="max"/> dolana dek);
    /// önceki sonucu siler.</summary>
    /// <param name="holder">Kilidi tutan bağlam (kancayı tetikleyen kaydınki).</param>
    /// <param name="connectionString">Testin veritabanı (<see cref="AppLockWaiterProbe.WaitForWaiterAsync"/>).</param>
    /// <param name="max">Yoklamanın üst sınırı; iddia edilmez.</param>
    public void Arm(DbContext holder, string connectionString, TimeSpan max)
    {
        _stillWaiting = false;
        Volatile.Write(ref _holder, holder);
        Volatile.Write(ref _probe, () => AppLockWaiterProbe.WaitForWaiterAsync(connectionString, max, CancellationToken.None));
    }

    public void Disarm()
    {
        Volatile.Write(ref _probe, null);
        Volatile.Write(ref _holder, null);
    }

    public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
        TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } context && ReferenceEquals(context, Volatile.Read(ref _holder))
            && Interlocked.Exchange(ref _probe, null) is { } probe)
            _stillWaiting = await probe();
        return result;
    }
}
