using OrderDeck.LicenseServer.Domain.Bank;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>Çekim işi her yeni GELEN, tutarı sıfır olmayan hareketi (kaydedildikten sonra) buraya verir; daha önce
/// yazılmış bir hareket (imleç geri sarılıp yeniden görülse de) ikinci kez verilmez. Üretimdeki uygulama
/// <see cref="MatchingBankTransactionSink"/>: kendi alt kapsamında değerlendirir, işin kendi iptali dışında hiçbir hata fırlatmaz.
/// <para>Verilen varlık çağrı sırasında izlenir (kayıtlı, Unchanged); sink döndükten sonra çekim işi onu
/// izleyiciden ayırır (Detached). Sink varlığı sonradan değiştirmek isterse kendi sorgusuyla yeniden okumalı.</para>
/// <para><b>Bağlantı sonu.</b> Çekim işi bir bağlantının çekimi nasıl biterse bitsin (başarı, sonraki sayfanın hatası, kimlik
/// değişimi, Obifin reddi, iptal) <see cref="FlushAsync"/>'i bir kez, <c>finally</c>'den ve <see cref="CancellationToken.None"/>
/// ile çağırır: sink o bağlantıda biriktirdiğini (yeni havale soruları, S3c planı Karar 4) bildirir. Sayfalar ayrı commit edilir;
/// commit'li sorunun bildirimi hata ya da iptalle düşseydi tarama onu bir daha değerlendirmez (<c>AlreadyDecided</c>), kayıp kalıcı
/// olurdu.</para></summary>
public interface IBankTransactionSink
{
    Task OnNewIncomingAsync(BankTransaction tx, CancellationToken ct);

    /// <summary>Bağlantının çekimi bitti: biriktirileni bildirir ve sayımı boşaltır. Hiç fırlatmaz: çekim işinin <c>finally</c>'si
    /// buna dayanır (fırlatsaydı asıl istisnanın yerine geçer, Obifin reddinde normal dönen iş Failed olurdu).</summary>
    Task FlushAsync(CancellationToken ct);
}

public sealed class NoopBankTransactionSink : IBankTransactionSink
{
    public Task OnNewIncomingAsync(BankTransaction tx, CancellationToken ct) => Task.CompletedTask;

    public Task FlushAsync(CancellationToken ct) => Task.CompletedTask;
}
