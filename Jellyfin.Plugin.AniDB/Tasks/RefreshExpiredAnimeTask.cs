using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AniDB.Providers;
using Jellyfin.Plugin.AniDB.Providers.AniDB;
using Jellyfin.Plugin.AniDB.Providers.AniDB.Metadata;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.AniDB.Tasks;

/// <summary>
/// Fetches the AniDB entries of the library whose cached copy has come due, and refreshes the
/// items filled from them.
/// </summary>
/// <remarks>
/// <para>
/// The cache schedule only says when a copy may be replaced; nothing replaces it until
/// something asks for it, and Jellyfin asks only when a file is added, someone refreshes an
/// item by hand, or a library's own refresh interval comes round for every show at once. Left at
/// that, an airing show keeps the placeholder titles of episodes AniDB has since named, and a
/// finished one may never be looked at again.
/// </para>
/// <para>
/// This task does the asking. Which entries are due is decided from the copies on disk, so the
/// check itself sends nothing. Only the due entries are fetched, through the same queue, spacing
/// and ban handling as every other request, airing shows first, and no more than
/// <see cref="MaxDownloadsPerRun"/> a run. What is left is first in line the next day.
/// </para>
/// </remarks>
public class RefreshExpiredAnimeTask : IScheduledTask
{
    /// <summary>
    /// The most entries one run fetches. On a library whose cache is empty, or after a long
    /// pause, this spreads the backlog over several days instead of spending it in one go.
    /// </summary>
    internal const int MaxDownloadsPerRun = 100;

    private readonly ILibraryManager _libraryManager;
    private readonly IProviderManager _providerManager;
    private readonly IFileSystem _fileSystem;
    private readonly IApplicationPaths _appPaths;
    private readonly ILogger<RefreshExpiredAnimeTask> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="RefreshExpiredAnimeTask"/> class.
    /// </summary>
    /// <param name="libraryManager">Instance of the <see cref="ILibraryManager"/> interface.</param>
    /// <param name="providerManager">Instance of the <see cref="IProviderManager"/> interface.</param>
    /// <param name="fileSystem">Instance of the <see cref="IFileSystem"/> interface.</param>
    /// <param name="appPaths">Instance of the <see cref="IApplicationPaths"/> interface.</param>
    /// <param name="logger">Instance of the <see cref="ILogger{RefreshExpiredAnimeTask}"/> interface.</param>
    public RefreshExpiredAnimeTask(
        ILibraryManager libraryManager,
        IProviderManager providerManager,
        IFileSystem fileSystem,
        IApplicationPaths appPaths,
        ILogger<RefreshExpiredAnimeTask> logger)
    {
        _libraryManager = libraryManager;
        _providerManager = providerManager;
        _fileSystem = fileSystem;
        _appPaths = appPaths;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Name => "Refresh due AniDB metadata";

    /// <inheritdoc />
    public string Key => "AniDbRefreshDueMetadata";

    /// <inheritdoc />
    public string Description => "Fetches the AniDB entries whose cached copy is due under the air date schedule, airing shows first, and refreshes the items filled from them. Entries that are not due are left alone and cost nothing.";

    /// <inheritdoc />
    public string Category => "AniDB";

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        yield return new TaskTriggerInfo
        {
            Type = TaskTriggerInfoType.DailyTrigger,
            TimeOfDayTicks = TimeSpan.FromHours(5).Ticks
        };
    }

    /// <inheritdoc />
    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var now = DateTime.UtcNow;
        var due = FindDueEntries(now);

        if (due.Count == 0)
        {
            _logger.LogInformation("No AniDB entry in the library is due to be fetched again");
            progress.Report(100);

            return;
        }

        var batch = due.Take(MaxDownloadsPerRun).ToList();

        _logger.LogInformation(
            "{DueCount} AniDB entries in the library are due to be fetched again; fetching {BatchCount} of them this run",
            due.Count,
            batch.Count);

        var fetched = new List<DueEntry>();

        for (var i = 0; i < batch.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var entry = batch[i];

            if (AniDbSeriesProvider.GetRemainingBanTime() > TimeSpan.Zero)
            {
                _logger.LogWarning(
                    "AniDB has banned this client, so the remaining {Remaining} due entries wait for the next run",
                    batch.Count - i);

                break;
            }

            try
            {
                await AniDbSeriesProvider.GetSeriesData(_appPaths, entry.AnimeId, cancellationToken).ConfigureAwait(false);
            }
            catch (AniDbBannedException ex)
            {
                _logger.LogWarning(
                    "AniDB banned this client while fetching anime {AnimeId} ({Message}), so the remaining {Remaining} due entries wait for the next run",
                    entry.AnimeId,
                    ex.Message,
                    batch.Count - i - 1);

                break;
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException
                || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                _logger.LogWarning(ex, "AniDB anime {AnimeId} could not be fetched; it stays due for the next run", entry.AnimeId);

                continue;
            }
            finally
            {
                progress.Report(90d * (i + 1) / batch.Count);
            }

            // A copy kept during a ban is returned without being replaced, and has nothing new
            // to hand on.
            if (WrittenAt(entry.AnimeId) != entry.WrittenAtUtc)
            {
                fetched.Add(entry);
            }
        }

        QueueRefreshes(fetched);

        progress.Report(100);
    }

    /// <summary>
    /// Orders the entries that are due: airing shows first, since they are the ones whose
    /// episodes are waiting on a title, then the rest by how far past due they are.
    /// </summary>
    /// <param name="entries">The due entries.</param>
    /// <returns>The entries in the order they are fetched.</returns>
    internal static List<DueEntry> Order(IEnumerable<DueEntry> entries)
        => entries
            .OrderBy(entry => entry.Airing ? 0 : 1)
            .ThenByDescending(entry => entry.Overdue)
            .ThenBy(entry => entry.AnimeId, StringComparer.Ordinal)
            .ToList();

    private List<DueEntry> FindDueEntries(DateTime nowUtc)
    {
        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Series, BaseItemKind.Season, BaseItemKind.Movie],
            IsVirtualItem = false,
            Recursive = true
        });

        var due = new List<DueEntry>();

        // Only anime still in the library are looked at. A copy left behind by a show since
        // removed is never read again, and fetching it would be a request for nothing.
        foreach (var group in items
            .Select(item => (Item: item, AnimeId: item.GetProviderId(ProviderNames.AniDb)))
            .Where(pair => !string.IsNullOrEmpty(pair.AnimeId))
            .GroupBy(pair => pair.AnimeId!, StringComparer.Ordinal))
        {
            var path = SeriesDataPath(group.Key);

            if (!AniDbSeriesProvider.NeedsDownload(path))
            {
                continue;
            }

            var fileInfo = new FileInfo(path);
            var cached = fileInfo.Exists && fileInfo.Length > 0;
            var maxAge = cached ? AniDbCacheSchedule.GetMaxAge(fileInfo, nowUtc) : TimeSpan.Zero;

            due.Add(new DueEntry(
                group.Key,
                group.Select(pair => pair.Item).ToList(),
                cached ? fileInfo.LastWriteTimeUtc : null,
                maxAge == AniDbCacheSchedule.Weekly,
                cached ? nowUtc - fileInfo.LastWriteTimeUtc - maxAge : TimeSpan.MaxValue));
        }

        return Order(due);
    }

    /// <summary>
    /// Asks Jellyfin to refresh the items filled from the entries just fetched, so that what
    /// changed reaches the library.
    /// </summary>
    /// <remarks>
    /// The refresh replaces what the providers return rather than only filling gaps: a gap-filling
    /// refresh keeps a placeholder title such as "Episode 5", which is not empty, and the real
    /// title would never arrive. Fields locked on an item are left alone either way. A season is
    /// left out where its series is being refreshed, which already takes in its seasons and
    /// episodes.
    /// </remarks>
    /// <param name="fetched">The entries fetched this run.</param>
    private void QueueRefreshes(List<DueEntry> fetched)
    {
        var items = fetched.SelectMany(entry => entry.Items).ToList();
        var series = items.OfType<Series>().Select(item => item.Id).ToHashSet();
        var queued = new HashSet<Guid>();

        foreach (var item in items)
        {
            if (item is Season season && series.Contains(season.SeriesId))
            {
                continue;
            }

            if (!queued.Add(item.Id))
            {
                continue;
            }

            _providerManager.QueueRefresh(
                item.Id,
                new MetadataRefreshOptions(new DirectoryService(_fileSystem))
                {
                    MetadataRefreshMode = MetadataRefreshMode.FullRefresh,
                    ImageRefreshMode = MetadataRefreshMode.Default,
                    ReplaceAllMetadata = true,
                    ReplaceAllImages = false,
                    IsAutomated = true
                },
                RefreshPriority.Low);
        }

        _logger.LogInformation(
            "Fetched {FetchedCount} AniDB entries and queued {ItemCount} library items to be refreshed from them",
            fetched.Count,
            queued.Count);
    }

    private string SeriesDataPath(string animeId)
        => Path.Combine(AniDbSeriesProvider.GetSeriesDataPath(_appPaths, animeId), "series.xml");

    private DateTime? WrittenAt(string animeId)
    {
        var fileInfo = new FileInfo(SeriesDataPath(animeId));

        return fileInfo.Exists ? fileInfo.LastWriteTimeUtc : null;
    }

    /// <summary>
    /// An AniDB entry whose cached copy is due, and the library items filled from it.
    /// </summary>
    /// <param name="AnimeId">The AniDB id of the entry.</param>
    /// <param name="Items">The series, seasons and movies that carry the id.</param>
    /// <param name="WrittenAtUtc">When the cached copy was written, or <c>null</c> when there is none.</param>
    /// <param name="Airing">Whether the entry is on the weekly check, which is to say airing or about to.</param>
    /// <param name="Overdue">How far past due the copy is; the most for an entry with no copy at all.</param>
    internal sealed record DueEntry(string AnimeId, IReadOnlyList<BaseItem> Items, DateTime? WrittenAtUtc, bool Airing, TimeSpan Overdue);
}
