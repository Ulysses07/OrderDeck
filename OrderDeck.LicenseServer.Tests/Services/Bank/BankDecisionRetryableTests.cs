using FluentAssertions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using OrderDeck.LicenseServer.Services.Bank;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// <see cref="BankPaymentDecisionService.IsRetryable"/> ve <see cref="BankPaymentDecisionService.SqlNumberOf"/> (saf; inceleme
/// bulgusu): kilitlenme kurbanı (1205) her biçimiyle yeniden denenir ve çakışma logu numarasını taşır. Prod'un varsayılan yürütme
/// stratejisi (<c>UseSqlServer</c>, <c>EnableRetryOnFailure</c> yok) 1205'i geçici hata sayıp <see cref="InvalidOperationException"/>'a
/// sarar: kayıtta <c>IOE → DbUpdateException → SqlException</c>, sorgu komutunda <c>IOE → SqlException</c>. Yalnız sarılmamış
/// biçimlere bakan süzgeç gerçek kilitlenmeyi tanımaz, dekont onayı ve iskeletin yolları 500 alırdı. Öbür yeniden denenebilir hatalar
/// (jeton, 2601/2627, 547, karar kilidi) strateji tarafından sarılmaz, sınıflamaları değişmez. Gerçek strateji hattındaki davranış
/// <see cref="BankDecisionDeadlockRelationalTests"/>'te (SQL Server).
/// </summary>
public sealed class BankDecisionRetryableTests
{
    private static SqlException Sql(int number) => SqlExceptionFactory.Create(number, "test: sql hatası");

    private static DbUpdateException Save(int sqlNumber) => new("test: kayıt düştü", Sql(sqlNumber));

    /// <summary>Varsayılan stratejinin sarması: geçici hata → "likely due to a transient failure".</summary>
    private static InvalidOperationException Transient(Exception inner) => new("test: geçici hata", inner);

    [Fact]
    public void Kilitlenme_kurbani_sarili_ve_ciplak_her_bicimde_yeniden_denenir_numarasi_1205()
    {
        foreach (var (why, ex) in new (string, Exception)[]
                 {
                     ("kayıtta, varsayılan strateji (prod'un biçimi)", Transient(Save(1205))),
                     ("sorgu komutunda, varsayılan strateji", Transient(Sql(1205))),
                     ("kayıtta, sarmalamayan strateji", Save(1205)),
                     ("satırlar okunurken (stratejinin dışı)", Sql(1205)),
                 })
        {
            BankPaymentDecisionService.IsRetryable(ex).Should().BeTrue(why);
            BankPaymentDecisionService.SqlNumberOf(ex).Should().Be(1205, why);
        }
    }

    /// <summary>Koruma: öbür yeniden denenebilir hatalar ve numaraları.</summary>
    [Fact]
    public void Obur_yeniden_denenebilir_hatalar_ve_numaralari_degismez()
    {
        foreach (var (why, ex, number) in new (string, Exception, int?)[]
                 {
                     ("jeton", new DbUpdateConcurrencyException("test: jeton çakışması"), null),
                     ("tekil indeks", Save(2601), 2601),
                     ("tekil kısıt", Save(2627), 2627),
                     ("yabancı anahtar", Save(547), 547),
                     ("karar kilidi", new BankDecisionBusyException(SalesCommandRejection.Stale("test: kilit")), null),
                 })
        {
            BankPaymentDecisionService.IsRetryable(ex).Should().BeTrue(why);
            BankPaymentDecisionService.SqlNumberOf(ex).Should().Be(number, why);
        }
    }

    /// <summary>Koruma: yalnız 1205 açılır. Sarılı zaman aşımı (-2; strateji onu da geçici sayar) ve başka numaralar yeniden
    /// denenmez, bugünkü gibi.</summary>
    [Fact]
    public void Kilitlenme_olmayan_hatalar_yeniden_denenmez()
    {
        foreach (var (why, ex) in new (string, Exception)[]
                 {
                     ("sarılı zaman aşımı", Transient(Sql(-2))),
                     ("sarılı tekil indeks", Transient(Save(2601))),
                     ("çıplak tekil indeks", Sql(2601)),
                     ("iç istisnasız", new InvalidOperationException("test: iç istisna yok")),
                 })
            BankPaymentDecisionService.IsRetryable(ex).Should().BeFalse(why);
    }
}
