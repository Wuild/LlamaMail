using System.Globalization;

namespace LlamaMail.Infrastructure;

/// <summary>
/// Formats presentation-only local dates and times using the operating
/// system's current regional settings.
/// </summary>
public static class LocalDateTimeFormatter
{
    private static CultureInfo Culture => CultureInfo.CurrentCulture;

    public static string ShortDate(DateTime value) =>
        value.ToString("d", Culture);

    public static string LongDate(DateTime value) =>
        value.ToString("D", Culture);

    public static string ShortTime(DateTime value) =>
        value.ToString("t", Culture);

    public static string LongTime(DateTime value) =>
        value.ToString("T", Culture);

    public static string ShortDateTime(DateTime value) =>
        value.ToString("g", Culture);

    public static string MonthAndYear(DateTime value) =>
        value.ToString("Y", Culture);

    public static string ShortDate(DateTimeOffset value) =>
        ShortDate(value.LocalDateTime);

    public static string LongDate(DateTimeOffset value) =>
        LongDate(value.LocalDateTime);

    public static string ShortTime(DateTimeOffset value) =>
        ShortTime(value.LocalDateTime);

    public static string ShortDateTime(DateTimeOffset value) =>
        ShortDateTime(value.LocalDateTime);

    public static string ShortTime(TimeSpan value) =>
        ShortTime(DateTime.Today.Add(value));

    public static string DateRange(DateTime start, DateTime end) =>
        $"{ShortDate(start)} – {ShortDate(end)}";

    public static string TimeRange(
        DateTimeOffset start,
        DateTimeOffset end) =>
        $"{ShortTime(start)}–{ShortTime(end)}";
}
