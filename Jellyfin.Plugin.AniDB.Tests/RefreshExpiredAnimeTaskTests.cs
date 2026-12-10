using System;
using System.Linq;
using Jellyfin.Plugin.AniDB.Tasks;
using MediaBrowser.Controller.Entities;
using Xunit;

namespace Jellyfin.Plugin.AniDB.Tests;

/// <summary>
/// Tests for the order the refresh task fetches due AniDB entries in.
/// </summary>
public class RefreshExpiredAnimeTaskTests
{
    /// <summary>
    /// Airing shows go first, then the rest by how far past due they are, an entry with no copy
    /// at all counting as furthest.
    /// </summary>
    [Fact]
    public void AiringShowsAreFetchedFirstThenMostOverdue()
    {
        var order = RefreshExpiredAnimeTask.Order(
        [
            Entry("1", airing: false, overdueDays: 3),
            Entry("2", airing: true, overdueDays: 1),
            Entry("3", airing: false, overdueDays: 40),
            new RefreshExpiredAnimeTask.DueEntry("4", Array.Empty<BaseItem>(), null, false, TimeSpan.MaxValue),
            Entry("5", airing: true, overdueDays: 2),
        ]);

        Assert.Equal(new[] { "5", "2", "4", "3", "1" }, order.Select(entry => entry.AnimeId));
    }

    private static RefreshExpiredAnimeTask.DueEntry Entry(string animeId, bool airing, int overdueDays)
        => new(animeId, Array.Empty<BaseItem>(), DateTime.UtcNow, airing, TimeSpan.FromDays(overdueDays));
}
