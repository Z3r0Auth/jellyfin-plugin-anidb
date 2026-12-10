using System;
using System.Collections.Generic;

namespace Jellyfin.Plugin.AniDB.Providers.AniDB.Metadata;

/// <summary>
/// The dates of an anime's run, as its cached document records them.
/// </summary>
/// <param name="Start">When the anime starts or started airing, if AniDB knows.</param>
/// <param name="End">When the anime finishes or finished airing, if AniDB knows.</param>
/// <param name="EpisodeAirDates">The air dates of its regular episodes, earliest first.</param>
internal sealed record AniDbRunDates(AniDbAirDate? Start, AniDbAirDate? End, IReadOnlyList<DateTime> EpisodeAirDates)
{
    /// <summary>
    /// Finds when the latest regular episode aired, counting only those that have.
    /// </summary>
    /// <param name="nowUtc">The current time.</param>
    /// <returns>The air date of the latest episode aired by then, or <c>null</c> when none has.</returns>
    public DateTime? LastAiredBy(DateTime nowUtc)
    {
        // Announced episodes are listed with the dates they will air, so the list runs on past
        // today for a show still airing.
        for (var i = EpisodeAirDates.Count - 1; i >= 0; i--)
        {
            if (EpisodeAirDates[i] <= nowUtc)
            {
                return EpisodeAirDates[i];
            }
        }

        return null;
    }
}
