using System.Globalization;

namespace OrderDeck.LicenseServer.Services.Sales;

/// <summary>
/// Yayın dışı satışın günü: <c>Europe/Istanbul</c> saatiyle 00:00'da başlar, ertesi 00:00'da biter.
/// Gün yalnız verilen andan hesaplanır; makinenin yerel saat dilimi, girdinin ofseti ve kültür sonucu değiştirmez.
/// Saat dilimi <c>PanelStatsController</c> kalıbıyla çözülür.
/// </summary>
public static class OffBroadcastCalendar
{
    private static readonly TimeZoneInfo Istanbul = TimeZoneInfo.FindSystemTimeZoneById(
        OperatingSystem.IsWindows() ? "Turkey Standard Time" : "Europe/Istanbul");

    /// <summary>Verilen anın İstanbul takvimindeki günü.</summary>
    public static DateOnly DayOf(DateTimeOffset now)
        => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, Istanbul).DateTime);

    /// <summary>Günün yarı açık penceresi [Start, End), UTC olarak: İstanbul'da o günün ve ertesi günün 00:00'ı.</summary>
    public static (DateTimeOffset Start, DateTimeOffset End) Window(DateOnly day)
        => (MidnightUtc(day), MidnightUtc(day.AddDays(1)));

    /// <summary>Günlük oturumun başlığı, örneğin "Yayın dışı satışlar — 18.12".</summary>
    public static string Title(DateOnly day)
        => "Yayın dışı satışlar — " + day.ToString("dd.MM", CultureInfo.InvariantCulture);

    private static DateTimeOffset MidnightUtc(DateOnly day)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        return new DateTimeOffset(local, Istanbul.GetUtcOffset(local)).ToUniversalTime();
    }
}
