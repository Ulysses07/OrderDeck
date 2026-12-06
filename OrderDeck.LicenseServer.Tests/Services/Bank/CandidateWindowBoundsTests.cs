using System.Globalization;
using FluentAssertions;
using OrderDeck.LicenseServer.Services.Bank;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Bank;

/// <summary>
/// <see cref="PaymentMatchReconciler.CandidateWindowBounds"/> (inceleme bulgusu): ±<see cref="PaymentMatchReconciler.CandidateWindow"/>
/// aday penceresi takvimin ucunda taşmaz, UTC'de <see cref="DateTimeOffset.MinValue"/> ve <see cref="DateTimeOffset.MaxValue"/>'ya
/// kırpılır; normal anda sınırlar <c>an ± pencere</c>'nin anlarıdır, ofsetleri UTC. Uçtaki her vakada eski ifade (<c>an ± pencere</c>)
/// atar: dekont onayının 500'ü oradan geliyordu. Saf fonksiyon; davranışı uçtan uca
/// <see cref="Controllers.Panel.PanelPaymentsBankChoiceTests"/> sınar.
/// </summary>
public sealed class CandidateWindowBoundsTests
{
    private static readonly TimeSpan Window = PaymentMatchReconciler.CandidateWindow;

    [Fact]
    public void Normal_anda_sinirlar_an_arti_eksi_pencere_ofset_UTC()
    {
        var at = new DateTimeOffset(2026, 12, 7, 15, 30, 0, TimeSpan.FromHours(3));

        var (start, end) = PaymentMatchReconciler.CandidateWindowBounds(at);

        start.Should().Be(at - Window);
        end.Should().Be(at + Window);
        (start.Offset, end.Offset).Should().Be((TimeSpan.Zero, TimeSpan.Zero));
    }

    /// <summary>Takvimin başı: başlangıç <see cref="DateTimeOffset.MinValue"/>, bitiş anın iki gün sonrası. Pozitif ofsetli anda
    /// <c>an - pencere</c>'nin yerel saati geçerli olsa da UTC'si 1. yıldan önce düşer, kurucu atardı.</summary>
    [Theory]
    [InlineData("0001-01-01T00:00:00+00:00")]
    [InlineData("0001-01-02T23:59:59.9999999+00:00")]
    [InlineData("0001-01-03T01:00:00+03:00")]
    public void Takvimin_basinda_baslangic_MinValue_olur(string text)
    {
        var at = DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);
        var old = () => at - Window;
        old.Should().Throw<ArgumentOutOfRangeException>("ön koşul: eski ifade taşar");

        var (start, end) = PaymentMatchReconciler.CandidateWindowBounds(at);

        start.Should().BeExactly(DateTimeOffset.MinValue);
        end.Should().Be(at + Window);
    }

    /// <summary>Takvimin sonu: bitiş <see cref="DateTimeOffset.MaxValue"/>, başlangıç anın iki gün öncesi. Negatif ofsetli anda
    /// <c>an + pencere</c>'nin yerel saati 10000. yıla taşar.</summary>
    [Theory]
    [InlineData("9999-12-31T23:59:59.9999999+00:00")]
    [InlineData("9999-12-31T00:00:00+00:00")]
    [InlineData("9999-12-30T22:00:00-03:00")]
    public void Takvimin_sonunda_bitis_MaxValue_olur(string text)
    {
        var at = DateTimeOffset.Parse(text, CultureInfo.InvariantCulture);
        var old = () => at + Window;
        old.Should().Throw<ArgumentOutOfRangeException>("ön koşul: eski ifade taşar");

        var (start, end) = PaymentMatchReconciler.CandidateWindowBounds(at);

        start.Should().Be(at - Window);
        end.Should().BeExactly(DateTimeOffset.MaxValue);
    }

    /// <summary>Sınır: an takvimin başından tam bir pencere sonra ya da sonundan tam bir pencere önceyse kırpma yoktur, sınır
    /// takvimin ucunun kendisidir.</summary>
    [Fact]
    public void Tam_bir_pencere_uzaklikta_sinir_takvimin_ucu()
    {
        var nearStart = DateTimeOffset.MinValue + Window;
        var nearEnd = DateTimeOffset.MaxValue - Window;

        PaymentMatchReconciler.CandidateWindowBounds(nearStart).Start.Should().BeExactly(DateTimeOffset.MinValue);
        PaymentMatchReconciler.CandidateWindowBounds(nearEnd).End.Should().BeExactly(DateTimeOffset.MaxValue);
    }
}
