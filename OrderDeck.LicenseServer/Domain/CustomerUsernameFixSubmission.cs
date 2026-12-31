namespace OrderDeck.LicenseServer.Domain;

/// <summary>
/// Düzeltme kaydının gönderim listesinin bir satırı (spec 2026-12-22 §13): R'ye kalıcı olarak bağlanan form gönderimi.
/// Liste iki yerden dolar: düzeltme anında T'nin kendi formları ve sonradan alınan, telefonu alınış anında R'ninkine
/// eşit formlar. Anahtar iki alanın birlikte. <see cref="IntakeFormSubmissionId"/>'ye yabancı anahtar yoktur: gönderim
/// silinse de liste kilitlenmez.
/// </summary>
public sealed class CustomerUsernameFixSubmission
{
    /// <summary>Düzeltme kaydı (<see cref="CustomerUsernameFixRecord.Id"/>); kayıtla kaskadla gider.</summary>
    public Guid FixRecordId { get; set; }

    /// <summary>Form gönderimi (<see cref="IntakeFormSubmission.Id"/>).</summary>
    public Guid IntakeFormSubmissionId { get; set; }
}
