using System;
using System.Globalization;

namespace Jellyfin.Plugin.AniDB.Providers.AniDB.Metadata;

/// <summary>
/// A date as AniDB records it, which is not always to the day. An entry announced for a year,
/// or for a month of it, carries only that much, so the date is held as the span of days it
/// could stand for.
/// </summary>
/// <param name="Earliest">The first day the date could mean, at midnight UTC.</param>
/// <param name="Latest">The last day the date could mean, at midnight UTC.</param>
internal readonly record struct AniDbAirDate(DateTime Earliest, DateTime Latest)
{
    private const DateTimeStyles ParseStyles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal;

    private static readonly string[] _dayFormats = ["yyyy-MM-dd", "yyyy-M-d"];

    private static readonly string[] _monthFormats = ["yyyy-MM", "yyyy-M"];

    /// <summary>
    /// Reads a date as AniDB writes it: a whole date, a year and month, or a year alone.
    /// </summary>
    /// <param name="value">The text of the date.</param>
    /// <returns>The span the date stands for, or <c>null</c> when there is no date to read.</returns>
    public static AniDbAirDate? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = value.Trim();

        if (DateTime.TryParseExact(text, _dayFormats, CultureInfo.InvariantCulture, ParseStyles, out var day))
        {
            return new AniDbAirDate(day.Date, day.Date);
        }

        if (DateTime.TryParseExact(text, _monthFormats, CultureInfo.InvariantCulture, ParseStyles, out var month))
        {
            var first = month.Date;

            return new AniDbAirDate(first, first.AddMonths(1).AddDays(-1));
        }

        if (text.Length == 4
            && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var year)
            && year >= DateTime.MinValue.Year
            && year < DateTime.MaxValue.Year)
        {
            var first = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            return new AniDbAirDate(first, first.AddYears(1).AddDays(-1));
        }

        // Anything else that still reads as a date is taken to the day, as it always has been.
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture, ParseStyles, out var other))
        {
            return new AniDbAirDate(other.Date, other.Date);
        }

        return null;
    }
}
