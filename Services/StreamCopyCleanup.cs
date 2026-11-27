using System.Collections.Concurrent;
using Gelato.Filters;
using Gelato.ScheduledTasks;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Gelato.Services;

/// <summary>
/// Removes Gelato's stream copy of a title once the library gets a downloaded file of it
/// (<see cref="Config.PluginConfiguration.RemoveStreamCopyOnDownload"/>), so the title is listed
/// once. Search already answers with the file; this takes the copy out of the Gelato library too.
/// </summary>
/// <remarks>
/// <para>
/// A movie copy goes as soon as the file is identified: its watch state moves to the file (unless
/// the file's is newer), and playlist and collection entries are rerouted to it. With "Show
/// streams for your own media" on, the file still offers the debrid streams as extra versions.
/// </para>
/// <para>
/// A series copy only goes while "Extend local series" is on: the download may hold a season or
/// two, and that option keeps streaming the episodes it lacks inside the local series. The tree
/// sync is queued right away so they are back within the minute. With it off the copy stays, as
/// the only place the missing episodes can be watched.
/// </para>
/// <para>
/// Insert, catalog import and search all count a file as the title already being in the library
/// (<see cref="GelatoManager.FindExistingItem"/>), so the copy is not made again afterwards.
/// </para>
/// </remarks>
public sealed class StreamCopyCleanup(
    ILibraryManager libraryManager,
    GelatoManager manager,
    DeleteResourceFilter deleter,
    ITaskManager taskManager,
    ILogger<StreamCopyCleanup> log
) : IHostedService
{
    // A new file is added, then refreshed: its ids arrive with the refresh. Waited out per item.
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<Guid, byte> _queued = new();

    public Task StartAsync(CancellationToken cancellationToken)
    {
        libraryManager.ItemAdded += OnItemChanged;
        libraryManager.ItemUpdated += OnItemChanged;
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        libraryManager.ItemAdded -= OnItemChanged;
        libraryManager.ItemUpdated -= OnItemChanged;
        return Task.CompletedTask;
    }

    private void OnItemChanged(object? sender, ItemChangeEventArgs e)
    {
        if (
            GelatoPlugin.Instance?.Configuration is not { RemoveStreamCopyOnDownload: true }
            || !IsDownload(e.Item)
            || !_queued.TryAdd(e.Item.Id, 0)
        )
        {
            return;
        }

        var id = e.Item.Id;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(Settle).ConfigureAwait(false);
                _queued.TryRemove(id, out _);
                if (libraryManager.GetItemById(id) is { } file && IsDownload(file))
                    await RemoveCopiesOfAsync(file).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Gelato: removing the stream copy of {Id} failed", id);
            }
        });
    }

    /// <summary>A movie or series on disk: not Gelato's placeholder, not a stream row.</summary>
    private static bool IsDownload(BaseItem? item) =>
        item is Movie or Series
        && !item.IsStreamRow()
        && !item.Path.IsGelatoUri()
        && item.IsFileProtocol
        && (item as Video)?.PrimaryVersionId is null;

    /// <summary>Gelato's own placeholders of the same title, found by its TMDB, IMDb or TVDB id.</summary>
    private List<BaseItem> FindCopies(BaseItem file)
    {
        // Only ids that name the title itself: movies of a collection share TmdbCollection.
        string[] keys = file is Series
            ? [nameof(MetadataProvider.Tmdb), nameof(MetadataProvider.Imdb), nameof(MetadataProvider.Tvdb)]
            : [nameof(MetadataProvider.Tmdb), nameof(MetadataProvider.Imdb)];
        var ids = file.ProviderIds
            .Where(p => keys.Contains(p.Key, StringComparer.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(p.Value))
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
        if (ids.Count == 0)
            return [];

        return libraryManager
            .GetItemList(
                new InternalItemsQuery
                {
                    IncludeItemTypes = [file.GetBaseItemKind()],
                    HasAnyProviderId = ids,
                    Recursive = true,
                    ExcludeTags = [GelatoManager.StreamTag],
                    IsDeadPerson = true, // skip Gelato's own query filters
                }
            )
            .Where(x =>
                x.Id != file.Id
                && x.Path.IsGelatoUri()
                && !x.IsStreamRow()
                && (x as Video)?.PrimaryVersionId is null
            )
            .ToList();
    }

    private async Task RemoveCopiesOfAsync(BaseItem file)
    {
        var copies = FindCopies(file);
        if (copies.Count == 0)
            return;

        if (file is Series && !GelatoPlugin.Instance!.Configuration.ExtendLocalSeriesTrees)
        {
            log.LogInformation(
                "Gelato: keeping the stream copy of {Name}: \"Extend local series\" is off, so it is where the episodes not downloaded stream",
                file.Name
            );
            return;
        }

        foreach (var copy in copies)
        {
            if (file is Movie movie && copy is Movie copyMovie)
            {
                manager.AdoptWatchState(movie, [copyMovie]);
                manager.RerouteLinks([copyMovie], movie.Id);
            }
            else if (file is Series series && copy is Series copySeries)
            {
                MoveEpisodeState(series, copySeries);
            }

            await manager.StopInsertRefreshAsync(copy.Id).ConfigureAwait(false);
            await deleter.DeleteItemAsync(copy).ConfigureAwait(false);
            log.LogInformation(
                "Gelato: removed the stream copy of {Name} ({CopyId}); the downloaded {Kind} {FileId} replaces it",
                file.Name,
                copy.Id,
                file.GetBaseItemKind(),
                file.Id
            );
        }

        // The episodes the download doesn't have stream inside the local series from now on.
        if (file is Series)
            taskManager.QueueScheduledTask<SyncSeriesTreesTask>();
    }

    /// <summary>
    /// The watch state and playlist entries of the copy's episodes, onto the local series'
    /// episodes of the same slot. Slots the download lacks keep theirs through Jellyfin's
    /// provider-id user data keys, which the episodes the tree sync adds share.
    /// </summary>
    private void MoveEpisodeState(Series series, Series copy)
    {
        var local = Episodes(series)
            .GroupBy(e => (e.ParentIndexNumber, e.IndexNumber))
            .ToDictionary(g => g.Key, g => g.First());

        foreach (var episode in Episodes(copy))
        {
            if (!local.TryGetValue((episode.ParentIndexNumber, episode.IndexNumber), out var target))
                continue;

            manager.AdoptWatchState(target, [episode]);
            manager.RerouteLinks([episode], target.Id);
        }
    }

    private IEnumerable<Episode> Episodes(Series series) =>
        libraryManager
            .GetItemList(
                new InternalItemsQuery
                {
                    AncestorIds = [series.Id],
                    IncludeItemTypes = [BaseItemKind.Episode],
                    Recursive = true,
                    IsDeadPerson = true,
                }
            )
            .OfType<Episode>()
            .Where(e => !e.IsStreamRow() && e.IndexNumber.HasValue && e.ParentIndexNumber.HasValue);
}
