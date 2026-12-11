using FluentAssertions;
using OrderDeck.LicenseServer.Services.Sync.Commands;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Sync;

/// <summary>
/// Kargo kilidinin adı (<see cref="SalesCommandLock.ShipmentResource"/>; S3d planı Görev 3, Karar 11): GUID'li müşteri Id'si küçük
/// harf "N"ye normalleştirilir, GUID'siz yerel Id ham kalır. Adımın <c>CustomerKey</c>'i küçük harftir, <c>CanonicalHexOfAsync</c>
/// asıl kaydı saklandığı harfle döndürür ve <c>sp_getapplock</c> adları ikili karşılaştırır: koşucu, <c>decide</c> ve iki kargo
/// komutu aynı müşteride aynı kilidi almalı. Bugünkü WPF küçük harf gönderir: prod'da kilit adı değişmez. Yalnız "N" biçimi GUID
/// sayılır (<c>PaymentPersonKey.TryParseGuid</c>, <c>CustomerIdResolver.CanonicalHexOfAsync</c>): tireli yazım ham kalır.
/// </summary>
public sealed class ShipmentLockNameTests
{
    [Theory]
    [InlineData("0123456789ABCDEF0123456789ABCDEF", "0123456789abcdef0123456789abcdef")]
    [InlineData("0123456789AbCdEf0123456789aBcDeF", "0123456789abcdef0123456789abcdef")]
    [InlineData("0123456789abcdef0123456789abcdef", "0123456789abcdef0123456789abcdef")]
    [InlineData("01234567-89AB-CDEF-0123-456789ABCDEF", "01234567-89AB-CDEF-0123-456789ABCDEF")]
    [InlineData("Yerel-1", "Yerel-1")]
    public void Kilit_adi_GUIDde_kucuk_harf_ham_Idde_aynen(string id, string beklenen)
    {
        var license = Guid.NewGuid();

        SalesCommandLock.ShipmentResource(license, id).Should().Be($"ship:{license:N}:{beklenen}");
    }
}
