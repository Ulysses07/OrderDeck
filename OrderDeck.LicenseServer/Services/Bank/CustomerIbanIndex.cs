using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace OrderDeck.LicenseServer.Services.Bank;

/// <summary>
/// IBAN bağının tek tekili (spec 2026-10-10 §2.5, §9): <c>(LicenseId, IbanHash, WpfCustomerId)</c>, bir müşteriye aynı
/// özetten tek bağ. Dar tekil <c>(LicenseId, IbanHash)</c> BankSharedIbanS3b göçüyle düştü: bir IBAN birden çok müşteriye
/// bağlanabilir. Bağı başka kayda taşıyan birleştirici (<see cref="CustomerSync.CustomerIdentityMerger"/>) asıl kayıtta aynı
/// özetli ikizi okumada arar ve ikisini tek satıra indirir; o okumadan sonra aynı özeti asıl kayda eşzamanlı öğreten bir
/// yazım (gölge öğrenme, "Evet") kaydı bu indekse çarptırır. Müşteri senkronu partiyi kimlik indeksindeki
/// (<see cref="CustomerSync.CustomerIdentityIndex"/>) gibi taze okumayla bir kez yeniden uygular, ikinci çarpma 409 (S3b
/// planı Karar 21); birleştirme işi grubu geri alır. Bugünkü akışlarda bu hataya yalnız birleştirme işi çarpar: senkron
/// için savunmadır.
/// </summary>
public static class CustomerIbanIndex
{
    /// <summary>EF'in adlandırdığı geniş tekil (LicenseDbContext; BankDecisionsS2a göçü).</summary>
    public const string Name = "IX_CustomerIbanMemories_LicenseId_IbanHash_WpfCustomerId";

    /// <summary>Kayıt bu indekse mi çarptı (SQL Server 2601/2627 ve iletide indeks adı). İleti tekil anahtarın DEĞERLERİNİ
    /// (IBAN özeti, müşteri Id'si) taşır: günlüğe yazılmaz.</summary>
    public static bool IsViolation(DbUpdateException ex)
        => ex.InnerException is SqlException { Number: 2601 or 2627 } sql
           && sql.Message.Contains(Name, StringComparison.Ordinal);
}
