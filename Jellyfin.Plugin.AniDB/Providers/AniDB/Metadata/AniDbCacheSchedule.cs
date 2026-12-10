using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Xml;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AniDB.Providers.AniDB.Metadata;

/// <summary>
/// Decides how long the cached document of an anime is good for, from where the anime stands
/// in its run.
/// </summary>
/// <remarks>
/// <para>
/// A document is all AniDB holds on an anime, episodes included, and getting a fresh one costs a
/// request. What changes in it depends on when it is asked: an anime still airing gains episodes,
/// titles and air dates every week, one finished last month is still being tidied up, and one
/// that ended years ago rarely changes at all. A single age for all of them either asks too often
/// about the finished ones, which across a large library is most of the requests made and the
/// way to a ban, or too rarely about the airing ones.
/// </para>
/// <para>
/// The schedule is measured from the start date and the final air date, and read from the
/// document itself, so deciding costs nothing. An anime with no end date is airing for as long
/// as its episodes keep coming; once none has aired for <see cref="StalledAfter"/>, its latest
/// episode stands in for the end.
/// </para>
/// </remarks>
internal static class AniDbCacheSchedule
{
    /// <summary>
    /// The extra days an anime's document is kept for each full year since the anime ended.
    /// Shows that ended in different years then come due on different days, rather than every
    /// show of a season being asked for on the same morning.
    /// </summary>
    internal const int StaggerDaysPerYear = 3;

    /// <summary>
    /// How often an anime is checked while it airs, and from shortly before it starts.
    /// </summary>
    internal static readonly TimeSpan Weekly = TimeSpan.FromDays(7);

    /// <summary>
    /// How often an anime is checked before its run draws near, and in the months after it ends.
    /// </summary>
    internal static readonly TimeSpan Fortnightly = TimeSpan.FromDays(14);

    /// <summary>
    /// How often an anime is checked from a few months after it ended until half a year after.
    /// </summary>
    internal static readonly TimeSpan Monthly = TimeSpan.FromDays(30);

    /// <summary>
    /// How often an anime is checked once it ended more than half a year ago, before the stagger.
    /// </summary>
    internal static readonly TimeSpan BiMonthly = TimeSpan.FromDays(60);

    /// <summary>
    /// How long before the first episode an anime moves to the weekly check, so that the
    /// episode list, titles and dates announced just before a premiere are picked up.
    /// </summary>
    internal static readonly TimeSpan LeadIn = TimeSpan.FromDays(14);

    /// <summary>
    /// How long after the final episode an anime stays on the weekly check, for the corrections
    /// that follow a finale.
    /// </summary>
    internal static readonly TimeSpan Tail = TimeSpan.FromDays(14);

    /// <summary>
    /// How long an anime with no end date may go without a new episode before it is taken to
    /// have ended with the latest one.
    /// </summary>
    internal static readonly TimeSpan StalledAfter = TimeSpan.FromDays(28);

    /// <summary>
    /// The age used when the document cannot be read for its dates. A week is what every
    /// document was given before the schedule, and asking again sooner would not make an
    /// unreadable file any more readable.
    /// </summary>
    private static readonly TimeSpan _unreadable = Weekly;

    /// <summary>
    /// The dates already read, by document path. Every episode of a show asks whether its
    /// document is due before it is read, and parsing the whole document each time to answer
    /// would cost more than the answer saves.
    /// </summary>
    private static readonly ConcurrentDictionary<string, CachedDates> _dates = new(StringComparer.Ordinal);

    /// <summary>
    /// How long the cached document of an anime is good for.
    /// </summary>
    /// <param name="seriesData">The cached document.</param>
    /// <param name="nowUtc">The current time.</param>
    /// <returns>How old the document may get before it is downloaded again.</returns>
    public static TimeSpan GetMaxAge(FileInfo seriesData, DateTime nowUtc)
    {
        ArgumentNullException.ThrowIfNull(seriesData);

        try
        {
            var dates = ReadDates(seriesData);

            return GetMaxAge(dates.Start, dates.End, dates.LastAiredBy(nowUtc), nowUtc);
        }
        catch (Exception ex) when (ex is IOException or XmlException or UnauthorizedAccessException)
        {
            AniDbSeriesProvider.Logger?.LogDebug(
                ex,
                "The dates in {Path} could not be read, so the document is kept for {MaxAge} as before",
                seriesData.FullName,
                _unreadable);

            return _unreadable;
        }
    }

    /// <summary>
    /// How long the cached document of an anime is good for, given its dates.
    /// </summary>
    /// <param name="start">When the anime starts or started airing, if AniDB knows.</param>
    /// <param name="end">When the anime finishes or finished airing, if AniDB knows.</param>
    /// <param name="lastAired">When its latest regular episode aired, up to now, if any has.</param>
    /// <param name="nowUtc">The current time.</param>
    /// <returns>How old the document may get before it is downloaded again.</returns>
    public static TimeSpan GetMaxAge(AniDbAirDate? start, AniDbAirDate? end, DateTime? lastAired, DateTime nowUtc)
    {
        // An anime with no start date has not been scheduled yet, and one whose run is still
        // more than the lead-in away has nothing new to say week to week. A partial start date
        // is read as its earliest day, so that doubt moves an anime to the weekly check sooner
        // rather than later.
        if (start is not { } started || nowUtc < started.Earliest - LeadIn)
        {
            return Fortnightly;
        }

        DateTime finalAir;

        if (end is { } ended)
        {
            // A partial end date is read as its latest day, keeping the anime weekly for as long
            // as it could still be airing.
            finalAir = ended.Latest;
        }
        else
        {
            // No end date means the anime is still airing, or has stopped without AniDB saying
            // so. The latest episode tells the two apart: while they keep coming it is weekly,
            // and once they stop the last of them is as good an end date as any.
            var latest = lastAired is { } aired && aired > started.Earliest ? aired : started.Earliest;

            if (nowUtc - latest <= StalledAfter)
            {
                return Weekly;
            }

            finalAir = latest;
        }

        if (nowUtc <= finalAir + Tail)
        {
            return Weekly;
        }

        TimeSpan interval;

        if (nowUtc <= (finalAir + Tail).AddMonths(2))
        {
            interval = Fortnightly;
        }
        else if (nowUtc <= finalAir.AddMonths(6))
        {
            interval = Monthly;
        }
        else
        {
            interval = BiMonthly;
        }

        return interval + TimeSpan.FromDays(StaggerDaysPerYear * FullYearsBetween(finalAir, nowUtc));
    }

    /// <summary>
    /// Counts the whole years from one time to a later one.
    /// </summary>
    /// <param name="from">The earlier time.</param>
    /// <param name="to">The later time.</param>
    /// <returns>The number of full years between them, or 0 when the second is not later.</returns>
    internal static int FullYearsBetween(DateTime from, DateTime to)
    {
        if (to <= from)
        {
            return 0;
        }

        var years = to.Year - from.Year;

        if (from.AddYears(years) > to)
        {
            years--;
        }

        return Math.Max(years, 0);
    }

    /// <summary>
    /// Reads the dates of an anime out of its cached document.
    /// </summary>
    /// <param name="path">The cached document.</param>
    /// <returns>The start and end dates, and the air dates of its regular episodes.</returns>
    internal static AniDbRunDates ParseDates(string path)
    {
        var settings = new XmlReaderSettings
        {
            CheckCharacters = false,
            IgnoreProcessingInstructions = true,
            IgnoreComments = true,
            ValidationType = ValidationType.None
        };

        AniDbAirDate? start = null;
        AniDbAirDate? end = null;
        var airDates = new List<DateTime>();

        using (var streamReader = new StreamReader(path, Encoding.UTF8))
        using (var reader = XmlReader.Create(streamReader, settings))
        {
            reader.MoveToContent();

            // Reading an element's content leaves the reader on the node after it, which may
            // be the next element, so the loop only moves on by itself when nothing has.
            var positioned = false;

            while (positioned || reader.Read())
            {
                positioned = false;

                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                switch (reader.Name)
                {
                    // Episodes carry an airdate of their own, never a startdate or an enddate,
                    // so these are the anime's.
                    case "startdate":
                        start = AniDbAirDate.Parse(reader.ReadElementContentAsString());
                        positioned = true;
                        break;

                    case "enddate":
                        end = AniDbAirDate.Parse(reader.ReadElementContentAsString());
                        positioned = true;
                        break;

                    case "episode":
                        using (var episode = reader.ReadSubtree())
                        {
                            ReadEpisode(episode, airDates);
                        }

                        break;
                }
            }
        }

        airDates.Sort();

        return new AniDbRunDates(start, end, airDates);
    }

    private static AniDbRunDates ReadDates(FileInfo seriesData)
    {
        var path = seriesData.FullName;

        if (_dates.TryGetValue(path, out var cached) && cached.Matches(seriesData))
        {
            return cached.Dates;
        }

        var dates = ParseDates(path);

        _dates[path] = new CachedDates(seriesData.LastWriteTimeUtc, seriesData.Length, dates);

        return dates;
    }

    private static void ReadEpisode(XmlReader episode, List<DateTime> airDates)
    {
        var regular = false;
        AniDbAirDate? airDate = null;

        var positioned = false;

        while (positioned || episode.Read())
        {
            positioned = false;

            if (episode.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            switch (episode.Name)
            {
                case "epno":
                    // Type 1 is a regular episode. Specials, credits and trailers are released
                    // on no schedule, and one of them turning up is not the show still airing.
                    regular = string.Equals(episode.GetAttribute("type"), "1", StringComparison.Ordinal);
                    break;

                case "airdate":
                    airDate = AniDbAirDate.Parse(episode.ReadElementContentAsString());
                    positioned = true;
                    break;
            }
        }

        if (regular && airDate is { } aired)
        {
            airDates.Add(aired.Earliest);
        }
    }

    /// <summary>
    /// Dates read from a document as it stood. Both the time and the length are held because a
    /// document rewritten within the resolution of the file system's timestamp is otherwise
    /// indistinguishable from the copy it replaced.
    /// </summary>
    /// <param name="WrittenAtUtc">When the document was last written.</param>
    /// <param name="Length">How long the document was.</param>
    /// <param name="Dates">The dates read from it.</param>
    private sealed record CachedDates(DateTime WrittenAtUtc, long Length, AniDbRunDates Dates)
    {
        public bool Matches(FileInfo fileInfo)
            => fileInfo.LastWriteTimeUtc == WrittenAtUtc && fileInfo.Length == Length;
    }
}
