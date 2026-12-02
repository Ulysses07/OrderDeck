using OrderDeck.LicenseServer.Domain.Bank;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>Çekim işi her yeni GELEN, tutarı sıfır olmayan hareketi (kaydedildikten sonra) buraya verir; daha önce
/// yazılmış bir hareket (imleç geri sarılıp yeniden görülse de) ikinci kez verilmez. Üretimdeki uygulama
/// <see cref="MatchingBankTransactionSink"/>: kendi alt kapsamında değerlendirir, işin kendi iptali dışında hiçbir hata fırlatmaz.
/// <para>Verilen varlık çağrı sırasında izlenir (kayıtlı, Unchanged); sink döndükten sonra çekim işi onu
/// izleyiciden ayırır (Detached). Sink varlığı sonradan değiştirmek isterse kendi sorgusuyla yeniden okumalı.</para></summary>
public interface IBankTransactionSink
{
    Task OnNewIncomingAsync(BankTransaction tx, CancellationToken ct);
}

public sealed class NoopBankTransactionSink : IBankTransactionSink
{
    public Task OnNewIncomingAsync(BankTransaction tx, CancellationToken ct) => Task.CompletedTask;
}
