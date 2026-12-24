using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OrderDeck.LicenseServer.Services.CustomerSync.UsernameFix;
using OrderDeck.LicenseServer.Services.Sync.PaymentRequests;
using OrderDeck.LicenseServer.Tests.TestHelpers;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.CustomerSync.UsernameFix;

/// <summary>
/// Yazım düzeltmesinin iki kilit bütçesi açılışta doğrulanır (bütün dal düzeltmesi W8A madde 9, w7b W7E K4):
/// <c>0 &lt; LockTimeout &lt;= 30 sn</c> ve <c>0 &lt; PaymentRequestLockTimeout &lt;= 30 sn</c>. Bağlayıcı <see cref="TimeSpan"/>'ı
/// "hh:mm:ss" okur; çıplak sayı gün demektir ("2" = 2 gün): bekleyen istek, kilit tutucusu takılırsa bağlantıyı ve HTTP isteğini
/// günlerce tutardı (komut süresi bütçeye göre uzar). 0 ya da eksi bütçe, kilit tutuluyken beklemeden <c>busy</c> verirdi.
/// Geçersiz değerle sunucu açılmaz; varsayılanlar ve sınırdaki geçerli değer geçer, kapatma anahtarı yine okunur.
/// </summary>
public sealed class CustomerUsernameFixOptionsValidationTests
{
    private const string LockTimeout = $"{CustomerUsernameFixOptions.Section}:{nameof(CustomerUsernameFixOptions.LockTimeout)}";

    private const string PaymentRequestLockTimeout =
        $"{CustomerUsernameFixOptions.Section}:{nameof(CustomerUsernameFixOptions.PaymentRequestLockTimeout)}";

    [Theory]
    [InlineData(LockTimeout, "00:00:00")]
    [InlineData(LockTimeout, "00:00:31")]
    [InlineData(PaymentRequestLockTimeout, "-00:00:01")]
    [InlineData(PaymentRequestLockTimeout, "2")]
    public void Gecersiz_butceyle_sunucu_acilmaz(string key, string value)
    {
        using var factory = new BudgetApiFactory(new Dictionary<string, string?> { [key] = value });

        // İstemci oluşturmak host'u kurar ve başlatır.
        var act = () => factory.CreateClient();

        var failure = act.Should().Throw<Exception>().Which;
        FindOptionsValidationException(failure)
            .Should().NotBeNull("bütçeler ValidateOnStart ile bağlı olmalı")
            .And.Subject.As<OptionsValidationException>()
            .Failures.Should().ContainMatch($"{key} *", "ileti hangi bütçenin geçersiz olduğunu söyler");
    }

    /// <summary>Bölüm yokken varsayılanlar (2 sn) ve sınırdaki geçerli değer (30 sn) geçer; anahtar bütçelerle birlikte okunur.</summary>
    [Fact]
    public void Varsayilanlar_ve_sinirdaki_deger_gecer_anahtar_okunur()
    {
        using (var defaults = new BudgetApiFactory(new Dictionary<string, string?>()))
        {
            defaults.CreateClient().Dispose();
            var options = Options(defaults);
            (options.LockTimeout, options.PaymentRequestLockTimeout, options.Enabled).Should().Be(
                (UsernameFixService.CustomerLockTimeout, PaymentRequestRules.CustomerLockTimeout, false));
        }

        using var edge = new BudgetApiFactory(new Dictionary<string, string?>
        {
            [LockTimeout] = "00:00:30",
            [PaymentRequestLockTimeout] = "00:00:30",
            [$"{CustomerUsernameFixOptions.Section}:{nameof(CustomerUsernameFixOptions.Enabled)}"] = "true",
        });
        edge.CreateClient().Dispose();
        var read = Options(edge);
        (read.LockTimeout, read.PaymentRequestLockTimeout, read.Enabled).Should().Be(
            (TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30), true), "sınır dahildir; anahtarın okunuşu değişmez");
    }

    private static CustomerUsernameFixOptions Options(ApiFactory factory) =>
        factory.Services.GetRequiredService<IOptionsMonitor<CustomerUsernameFixOptions>>().CurrentValue;

    /// <summary><see cref="ApiFactory"/> + verilen <c>CustomerUsernameFix</c> ayarları.</summary>
    private sealed class BudgetApiFactory(IDictionary<string, string?> settings) : ApiFactory
    {
        protected override IDictionary<string, string?> ExtraConfig => settings;
    }

    /// <summary>Doğrulama hatası doğrudan ya da <c>AggregateException</c> içinde gelebilir
    /// (<c>PersonBalanceOptionsTests</c> deseni).</summary>
    private static OptionsValidationException? FindOptionsValidationException(Exception? ex)
    {
        while (ex is not null)
        {
            if (ex is OptionsValidationException ove) return ove;
            if (ex is AggregateException agg)
            {
                foreach (var inner in agg.Flatten().InnerExceptions)
                {
                    var found = FindOptionsValidationException(inner);
                    if (found is not null) return found;
                }
                return null;
            }
            ex = ex.InnerException;
        }
        return null;
    }
}
