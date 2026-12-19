using System.Globalization;
using FluentAssertions;
using OrderDeck.LicenseServer.Services.Sales;
using Xunit;

namespace OrderDeck.LicenseServer.Tests.Services.Sales;

/// <summary>
/// Yayın dışı gün İstanbul saatiyle 00:00'da başlar. Girdinin ofseti ve iş parçacığının kültürü sonucu
/// değiştirmez. Makinenin yerel saat dilimi testte değiştirilemez; tip onu hiç okumaz (yalnız İstanbul'u çözer).
/// </summary>
public class OffBroadcastCalendarTests
{
    private static readonly DateOnly Dec18 = new(2026, 12, 18);

    [Fact]
    public void GunSiniri_IstanbulGeceYarisi()
    {
        OffBroadcastCalendar.DayOf(Utc("2026-12-18T20:59:59.999Z")).Should().Be(new DateOnly(2026, 12, 18));
        OffBroadcastCalendar.DayOf(Utc("2026-12-18T21:00:00Z")).Should().Be(new DateOnly(2026, 12, 19));

        var (start, end) = OffBroadcastCalendar.Window(Dec18);
        start.Should().BeExactly(Utc("2026-12-17T21:00:00Z"));
        end.Should().BeExactly(Utc("2026-12-18T21:00:00Z"));

        // Pencere yarı açık: başlangıç günün ilk anı, bitiş ertesi günün ilk anı.
        OffBroadcastCalendar.DayOf(start).Should().Be(Dec18);
        OffBroadcastCalendar.DayOf(end.AddTicks(-1)).Should().Be(Dec18);
        OffBroadcastCalendar.DayOf(end).Should().Be(Dec18.AddDays(1));

        OffBroadcastCalendar.Title(Dec18).Should().Be("Yayın dışı satışlar — 18.12");
    }

    [Fact]
    public void YilDonumu_31AraliktanBirOcaga()
    {
        var dec31 = new DateOnly(2026, 12, 31);
        var jan1 = new DateOnly(2027, 1, 1);

        OffBroadcastCalendar.DayOf(Utc("2026-12-31T20:59:59.999Z")).Should().Be(dec31);
        OffBroadcastCalendar.DayOf(Utc("2026-12-31T21:00:00Z")).Should().Be(jan1);

        var (decStart, decEnd) = OffBroadcastCalendar.Window(dec31);
        decStart.Should().BeExactly(Utc("2026-12-30T21:00:00Z"));
        decEnd.Should().BeExactly(Utc("2026-12-31T21:00:00Z"));

        var (janStart, janEnd) = OffBroadcastCalendar.Window(jan1);
        janStart.Should().BeExactly(decEnd);
        janEnd.Should().BeExactly(Utc("2027-01-01T21:00:00Z"));

        OffBroadcastCalendar.Title(dec31).Should().Be("Yayın dışı satışlar — 31.12");
        OffBroadcastCalendar.Title(jan1).Should().Be("Yayın dışı satışlar — 01.01");
    }

    // İstanbul'da 19.12 00:30. UTC'de ve batıdaki ofsetlerde aynı an hâlâ 18.12'dir; günü girdinin
    // kendi tarihi belirlerse sonuç kayar. ToLocalTime() yalnız makinenin o anki ofsetini bir girdi ofseti
    // olarak ekler (geliştirme PC'sinde İstanbul, CI'da UTC); yerel saat diliminden bağımsızlığı kanıtlamaz.
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(-5)]
    [InlineData(-12)]
    [InlineData(14)]
    public void AyniAn_GirdininOfsetindenBagimsiz(int offsetHours)
    {
        var instant = Utc("2026-12-18T21:30:00Z");
        var expected = new DateOnly(2026, 12, 19);

        OffBroadcastCalendar.DayOf(instant.ToOffset(TimeSpan.FromHours(offsetHours))).Should().Be(expected);
        OffBroadcastCalendar.DayOf(instant.ToLocalTime()).Should().Be(expected);

        var (start, end) = OffBroadcastCalendar.Window(expected);
        start.Should().BeExactly(Utc("2026-12-18T21:00:00Z"));
        end.Should().BeExactly(Utc("2026-12-19T21:00:00Z"));
    }

    [Theory]
    [InlineData("ar-SA")]
    [InlineData("fa-IR")]
    [InlineData("tr-TR")]
    [InlineData("en-US")]
    public void Baslik_KulturdenBagimsiz(string culture)
    {
        var previous = CultureInfo.CurrentCulture;
        var previousUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = new CultureInfo(culture);

            OffBroadcastCalendar.Title(Dec18).Should().Be("Yayın dışı satışlar — 18.12");
            OffBroadcastCalendar.DayOf(Utc("2026-12-18T21:00:00Z")).Should().Be(new DateOnly(2026, 12, 19));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
            CultureInfo.CurrentUICulture = previousUi;
        }
    }

    private static DateTimeOffset Utc(string iso) =>
        DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal);
}
