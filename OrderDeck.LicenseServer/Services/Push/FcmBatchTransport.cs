using FirebaseAdmin.Messaging;

namespace OrderDeck.LicenseServer.Services.Push;

/// <summary>Tek iletinin FCM sonucu; sıra gönderilen ileti listesinin sırasıdır.</summary>
/// <param name="Code">Başarısız iletinin FCM hata kodu; başarıda null.</param>
/// <param name="Error">FCM'in serbest metin iletisi; yalnız eski adres sınıflandırması için okunur.</param>
public sealed record PushSendResult(bool IsSuccess, MessagingErrorCode? Code, string? Error);

/// <summary>
/// <see cref="FcmNotificationSender"/>'ın dış FCM çağrısı. Alıcı seçimi ve ileti hazırlığı göndericide kalır; bu
/// katman yalnız hazırlanmış listeyi Google'a iletir ve sonuçları aynı sırayla döndürür. Testler yalnız bunu
/// değiştirerek gerçek göndericinin hazırladığı ileti listesini ağa çıkmadan görür.
/// </summary>
public interface IFcmBatchTransport
{
    Task<IReadOnlyList<PushSendResult>> SendEachAsync(IReadOnlyList<Message> messages, CancellationToken ct);
}

/// <summary>Firebase Admin SDK üzerinden gerçek gönderim (<see cref="FirebaseMessaging.SendEachAsync(IEnumerable{Message}, CancellationToken)"/>).</summary>
public sealed class FcmBatchTransport(FirebaseMessaging messaging) : IFcmBatchTransport
{
    public async Task<IReadOnlyList<PushSendResult>> SendEachAsync(IReadOnlyList<Message> messages, CancellationToken ct)
    {
        var response = await messaging.SendEachAsync(messages, ct);
        return response.Responses
            .Select(r => new PushSendResult(r.IsSuccess, r.Exception?.MessagingErrorCode, r.Exception?.Message))
            .ToList();
    }
}
