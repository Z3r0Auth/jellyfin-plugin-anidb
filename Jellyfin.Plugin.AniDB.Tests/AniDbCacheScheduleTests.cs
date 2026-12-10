using System;
using System.IO;
using Jellyfin.Plugin.AniDB.Providers.AniDB.Metadata;
using Xunit;

namespace Jellyfin.Plugin.AniDB.Tests;

/// <summary>
/// Tests for how long a cached AniDB document is kept, from where its anime stands in its run.
/// </summary>
public class AniDbCacheScheduleTests
{
    private static readonly DateTime Now = Utc(2026, 12, 10);

    /// <summary>
    /// An anime AniDB has no start date for has not been scheduled, and is checked every two weeks.
    /// </summary>
    [Fact]
    public void UnscheduledAnimeIsCheckedFortnightly()
        => Assert.Equal(AniDbCacheSchedule.Fortnightly, AniDbCacheSchedule.GetMaxAge(null, null, null, Now));

    /// <summary>
    /// Before the two weeks leading up to the premiere, an anime is checked every two weeks, and
    /// from then on weekly.
    /// </summary>
    /// <param name="daysToPremiere">How many days from now the first episode airs.</param>
    /// <param name="expectedDays">The age the document may reach, in days.</param>
    [Theory]
    [InlineData(60, 14)]
    [InlineData(15, 14)]
    [InlineData(14, 7)]
    [InlineData(3, 7)]
    public void PremiereMovesAnimeToWeekly(int daysToPremiere, int expectedDays)
    {
        var start = Day(Now.AddDays(daysToPremiere));

        Assert.Equal(TimeSpan.FromDays(expectedDays), AniDbCacheSchedule.GetMaxAge(start, Day(Now.AddDays(daysToPremiere + 80)), null, Now));
    }

    /// <summary>
    /// The cadence after the final episode: weekly for two weeks, every two weeks for two months
    /// after that, monthly until half a year, then every two months.
    /// </summary>
    /// <param name="daysSinceEnd">How many days ago the final episode aired.</param>
    /// <param name="expectedDays">The age the document may reach, in days.</param>
    [Theory]
    [InlineData(0, 7)]
    [InlineData(14, 7)]
    [InlineData(15, 14)]
    [InlineData(70, 14)]
    [InlineData(80, 30)]
    [InlineData(170, 30)]
    [InlineData(200, 60)]
    [InlineData(364, 60)]
    public void EndedAnimeSlowsDownInSteps(int daysSinceEnd, int expectedDays)
    {
        var end = Now.AddDays(-daysSinceEnd);

        Assert.Equal(TimeSpan.FromDays(expectedDays), AniDbCacheSchedule.GetMaxAge(Day(end.AddDays(-80)), Day(end), null, Now));
    }

    /// <summary>
    /// Each full year since the end adds three days, so shows that ended in different years come
    /// due on different days.
    /// </summary>
    /// <param name="yearsSinceEnd">How many years ago the final episode aired.</param>
    /// <param name="expectedDays">The age the document may reach, in days.</param>
    [Theory]
    [InlineData(1, 63)]
    [InlineData(2, 66)]
    [InlineData(10, 90)]
    public void OlderAnimeIsStaggeredByYear(int yearsSinceEnd, int expectedDays)
    {
        var end = Now.AddYears(-yearsSinceEnd);

        Assert.Equal(TimeSpan.FromDays(expectedDays), AniDbCacheSchedule.GetMaxAge(Day(end.AddMonths(-3)), Day(end), null, Now));
    }

    /// <summary>
    /// A year not yet complete adds nothing.
    /// </summary>
    [Fact]
    public void PartYearsAddNothing()
    {
        Assert.Equal(0, AniDbCacheSchedule.FullYearsBetween(Utc(2025, 12, 11), Now));
        Assert.Equal(1, AniDbCacheSchedule.FullYearsBetween(Utc(2025, 12, 10), Now));
        Assert.Equal(0, AniDbCacheSchedule.FullYearsBetween(Now, Now.AddDays(-1)));
    }

    /// <summary>
    /// An anime with no end date stays weekly while its episodes keep coming, however long it
    /// has been airing.
    /// </summary>
    [Fact]
    public void OngoingAnimeStaysWeeklyWhileEpisodesAir()
        => Assert.Equal(AniDbCacheSchedule.Weekly, AniDbCacheSchedule.GetMaxAge(Day(Utc(1999, 10, 20)), null, Now.AddDays(-6), Now));

    /// <summary>
    /// Once four weeks pass without a new episode, the latest one is taken as the end, and the
    /// schedule for an ended anime takes over from there.
    /// </summary>
    /// <param name="daysSinceLastEpisode">How many days ago the latest episode aired.</param>
    /// <param name="expectedDays">The age the document may reach, in days.</param>
    [Theory]
    [InlineData(28, 7)]
    [InlineData(29, 14)]
    [InlineData(120, 30)]
    [InlineData(400, 63)]
    public void StalledOngoingAnimeEndsAtItsLatestEpisode(int daysSinceLastEpisode, int expectedDays)
        => Assert.Equal(
            TimeSpan.FromDays(expectedDays),
            AniDbCacheSchedule.GetMaxAge(Day(Utc(2010, 4, 1)), null, Now.AddDays(-daysSinceLastEpisode), Now));

    /// <summary>
    /// An anime with no end date and no episode dates is weekly for four weeks from its start.
    /// </summary>
    [Fact]
    public void OngoingAnimeWithoutEpisodesCountsFromItsStart()
    {
        Assert.Equal(AniDbCacheSchedule.Weekly, AniDbCacheSchedule.GetMaxAge(Day(Now.AddDays(-20)), null, null, Now));
        Assert.Equal(AniDbCacheSchedule.Fortnightly, AniDbCacheSchedule.GetMaxAge(Day(Now.AddDays(-40)), null, null, Now));
    }

    /// <summary>
    /// A start date given only to the month or the year is read as its earliest day, and an end
    /// date as its latest, so that doubt keeps an anime on the weekly check.
    /// </summary>
    [Fact]
    public void PartialDatesLeanTowardsWeekly()
    {
        // Announced for January: two weeks before the 1st is the 18th of December.
        Assert.Equal(AniDbCacheSchedule.Weekly, AniDbCacheSchedule.GetMaxAge(AniDbAirDate.Parse("2027-01"), null, null, Utc(2026, 12, 20)));

        // Ended some time in 2026: the 31st of December is still to come.
        Assert.Equal(AniDbCacheSchedule.Weekly, AniDbCacheSchedule.GetMaxAge(AniDbAirDate.Parse("2026-01"), AniDbAirDate.Parse("2026"), null, Now));
    }

    /// <summary>
    /// A date is read whole, to the month or to the year.
    /// </summary>
    [Fact]
    public void DatesAreReadToTheirPrecision()
    {
        Assert.Equal((AniDbAirDate?)new AniDbAirDate(Utc(2024, 4, 6), Utc(2024, 4, 6)), AniDbAirDate.Parse("2024-04-06"));
        Assert.Equal((AniDbAirDate?)new AniDbAirDate(Utc(2024, 2, 1), Utc(2024, 2, 29)), AniDbAirDate.Parse("2024-02"));
        Assert.Equal((AniDbAirDate?)new AniDbAirDate(Utc(2024, 1, 1), Utc(2024, 12, 31)), AniDbAirDate.Parse("2024"));
        Assert.Null(AniDbAirDate.Parse(string.Empty));
        Assert.Null(AniDbAirDate.Parse("unknown"));
    }

    /// <summary>
    /// The dates come out of the cached document: the anime's own, and the air dates of its
    /// regular episodes only, whatever order they are listed in.
    /// </summary>
    [Fact]
    public void DatesAreReadFromTheDocument()
    {
        var path = Path.GetTempFileName();

        try
        {
            File.WriteAllText(
                path,
                """
                <anime id="1" restricted="false"><type>TV Series</type><episodecount>3</episodecount><startdate>2026-10-02</startdate><titles><title xml:lang="x-jat" type="main">Test</title></titles><episodes><episode id="3"><epno type="1">2</epno><airdate>2026-10-09</airdate></episode><episode id="4"><epno type="2">1</epno><airdate>2026-12-01</airdate></episode><episode id="2"><epno type="1">1</epno><airdate>2026-10-02</airdate></episode><episode id="5"><epno type="1">3</epno><airdate>2027-01-15</airdate></episode></episodes></anime>
                """);

            var dates = AniDbCacheSchedule.ParseDates(path);

            Assert.Equal((AniDbAirDate?)new AniDbAirDate(Utc(2026, 10, 2), Utc(2026, 10, 2)), dates.Start);
            Assert.Null(dates.End);
            Assert.Equal(new[] { Utc(2026, 10, 2), Utc(2026, 10, 9), Utc(2027, 1, 15) }, dates.EpisodeAirDates);

            // The special in December is not the show still airing, and the third episode has
            // not aired yet.
            Assert.Equal((DateTime?)Utc(2026, 10, 9), dates.LastAiredBy(Now));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>
    /// A document that cannot be read keeps the week every document used to be given.
    /// </summary>
    [Fact]
    public void UnreadableDocumentIsKeptForAWeek()
    {
        var path = Path.GetTempFileName();

        try
        {
            File.WriteAllText(path, "<anime><startdate>2026");

            Assert.Equal(AniDbCacheSchedule.Weekly, AniDbCacheSchedule.GetMaxAge(new FileInfo(path), Now));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static DateTime Utc(int year, int month, int day)
        => new(year, month, day, 0, 0, 0, DateTimeKind.Utc);

    private static AniDbAirDate Day(DateTime date)
        => new(date.Date, date.Date);
}
