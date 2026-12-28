using System.Reflection;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrderDeck.App.Services.Sms;
using OrderDeck.App.ViewModels;
using Xunit;

namespace OrderDeck.Tests.App;

/// <summary>
/// SMS reddinin DI kayıtları. Kartın servisi isteğe bağlı kurucu parametresi: kayıt unutulursa DI onu sessizce
/// null geçer ve SMS satırı sahada hiç görünmez — hata vermeden. Arka plan servisi unutulursa çevrimdışı girilen
/// ret kart yeniden açılmadıkça hiç gitmez. AppHost geçici kökte kurulur (TestAssemblyInit).
/// </summary>
public sealed class SmsRevocationDiTests
{
    [Fact]
    public void Musteri_karti_tekil_ret_servisini_alir()
    {
        using var host = new global::OrderDeck.App.AppHost();
        var service = host.Services.GetRequiredService<SmsRevocationService>();

        host.Services.GetRequiredService<SmsRevocationService>().Should().BeSameAs(service);
        var card = host.Services.GetRequiredService<CustomerDetailViewModel>();
        typeof(CustomerDetailViewModel)
            .GetField("_smsRevocations", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(card).Should().BeSameAs(service, "kart ve arka plan servisi aynı kuyruğu ve kilidi görmeli");
    }

    [Fact]
    public void Arka_plan_gonderimi_kayitli()
    {
        using var host = new global::OrderDeck.App.AppHost();

        host.Services.GetServices<IHostedService>().OfType<SmsRevocationPushHostedService>()
            .Should().ContainSingle();
    }
}
