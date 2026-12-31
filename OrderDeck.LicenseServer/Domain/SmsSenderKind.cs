namespace OrderDeck.LicenseServer.Domain;

/// <summary>Toplu SMS'te gönderici kimliğinin türü (m.8): tacir MERSİS ile,
/// esnaf ad soyad ve VKN/TCKN ile tanıtılır.</summary>
public enum SmsSenderKind
{
    Tacir = 1,
    Esnaf = 2,
}
