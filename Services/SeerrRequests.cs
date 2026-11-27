using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging;

namespace Gelato.Services;

/// <summary>
/// Files requests in Seerr (Jellyseerr, Overseerr) for Jellyfin users, for the Request button on
/// search results (<see cref="Controllers.RequestController"/>). The request is made as the Seerr
/// user Seerr imported from the Jellyfin user, so their approval rules and quotas apply, and Seerr
/// hands it to Radarr or Sonarr as with any other request. The Seerr API key stays on the server.
/// </summary>
public sealed class SeerrRequests(
    ILibraryManager libraryManager,
    GelatoManager manager,
    TmdbClient tmdb,
    IHttpClientFactory httpClientFactory,
    ILogger<SeerrRequests> log
)
{
    /// <summary>Seerr's media status (MediaStatus in Seerr's source).</summary>
    public enum MediaStatus
    {
        Unknown = 1,
        Pending = 2,
        Processing = 3,
        PartiallyAvailable = 4,
        Available = 5,
        Deleted = 7,
    }

    private static readonly TimeSpan StatusTtl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan UsersTtl = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<string, (DateTime At, SeerrMedia? Media)> _status = new();
    private (DateTime At, List<SeerrUser> Users)? _users;

    /// <summary>What a search result is, for the buttons on its card.</summary>
    public sealed record Title(
        Guid ItemId,
        string MediaType,
        int? TmdbId,
        string Name,
        bool IsStreamCopy,
        bool IsDownloaded
    );

    public static bool IsConfigured(Config.PluginConfiguration cfg) =>
        !string.IsNullOrWhiteSpace(cfg.SeerrUrl) && !string.IsNullOrWhiteSpace(cfg.SeerrApiKey);

    /// <summary>
    /// The title behind a search result's id: a library item (a Gelato title, a file, or a
    /// version of either), or a result Gelato has not put in the library yet (its saved meta).
    /// </summary>
    public async Task<Title?> ResolveAsync(Guid id, CancellationToken ct)
    {
        if (libraryManager.GetItemById(id) is { } item)
        {
            if (item is Video { PrimaryVersionId: { } primaryId } && libraryManager.GetItemById(primaryId) is { } primary)
                item = primary;

            BaseItem? idSource = item switch
            {
                Episode e => e.Series,
                Season s => s.Series,
                _ => item,
            };
            var mediaType = idSource is Series ? "tv" : idSource is Movie ? "movie" : null;
            if (mediaType is null)
                return null;

            var tmdbId = await TmdbIdAsync(idSource!.ProviderIds, mediaType, ct).ConfigureAwait(false);
            return new Title(
                item.Id,
                mediaType,
                tmdbId,
                idSource.Name,
                IsStreamCopy: idSource.Path.IsGelatoUri(),
                IsDownloaded: HasDownload(idSource)
            );
        }

        if (manager.GetStremioMeta(id) is { } meta)
        {
            var mediaType = meta.Type switch
            {
                StremioMediaType.Movie => "movie",
                StremioMediaType.Series => "tv",
                _ => null,
            };
            if (mediaType is null)
                return null;

            var tmdbId = await TmdbIdAsync(meta.GetProviderIds(), mediaType, ct).ConfigureAwait(false);
            return new Title(id, mediaType, tmdbId, meta.GetName(), IsStreamCopy: true, IsDownloaded: false);
        }

        return null;
    }

    /// <summary>Whether the library holds the title as a file (not a Gelato copy).</summary>
    private bool HasDownload(BaseItem title) =>
        !title.Path.IsGelatoUri() && title.IsFileProtocol && !title.IsStreamRow();

    private async Task<int?> TmdbIdAsync(Dictionary<string, string> ids, string mediaType, CancellationToken ct)
    {
        if (ids.TryGetValue(nameof(MetadataProvider.Tmdb), out var tmdbText) && int.TryParse(tmdbText, out var direct))
            return direct;

        if (ids.TryGetValue(nameof(MetadataProvider.Imdb), out var imdb) && !string.IsNullOrWhiteSpace(imdb))
        {
            var found = await tmdb
                .FindIdAsync(
                    imdb,
                    "imdb_id",
                    mediaType == "tv" ? StremioMediaType.Series : StremioMediaType.Movie,
                    ct
                )
                .ConfigureAwait(false);
            if (int.TryParse(found, out var viaImdb))
                return viaImdb;
        }

        return null;
    }

    /// <summary>Seerr's record of a title (status, seasons); cached for a minute.</summary>
    public async Task<SeerrMedia?> GetMediaAsync(string mediaType, int tmdbId, CancellationToken ct, bool fresh = false)
    {
        var key = $"{mediaType}:{tmdbId}";
        if (!fresh && _status.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < StatusTtl)
            return hit.Media;

        using var response = await SendAsync(HttpMethod.Get, $"api/v1/{mediaType}/{tmdbId}", null, ct).ConfigureAwait(false);
        SeerrMedia? media = null;
        if (response.IsSuccessStatusCode)
            media = await response.Content.ReadFromJsonAsync<SeerrMedia>(JsonOptions, ct).ConfigureAwait(false);
        else
            log.LogDebug("Gelato: Seerr has no {Type} {Tmdb} ({Status})", mediaType, tmdbId, (int)response.StatusCode);

        _status[key] = (DateTime.UtcNow, media);
        return media;
    }

    /// <summary>
    /// Files a request as the Seerr user of <paramref name="user"/> (or the API key's owner when
    /// Seerr doesn't know them). For a series, <paramref name="seasons"/> null requests every
    /// season Seerr lists that isn't requested or available yet.
    /// </summary>
    public async Task<(bool Ok, string Message)> RequestAsync(
        Title title,
        User user,
        IReadOnlyList<int>? seasons,
        CancellationToken ct
    )
    {
        if (title.TmdbId is not { } tmdbId)
            return (false, $"{title.Name} has no TMDB id, which Seerr needs.");

        var seerrUserId = await FindSeerrUserAsync(user, ct).ConfigureAwait(false);
        var body = new RequestBody
        {
            MediaType = title.MediaType,
            MediaId = tmdbId,
            UserId = seerrUserId,
        };
        if (title.MediaType == "tv")
        {
            body.Seasons = seasons is { Count: > 0 } ? seasons.ToList() : await OpenSeasonsAsync(tmdbId, ct).ConfigureAwait(false);
            if (body.Seasons.Count == 0)
                return (false, $"Every season of {title.Name} is already requested or available.");
        }

        using var response = await SendAsync(
                HttpMethod.Post,
                "api/v1/request",
                // Buffered, with a Content-Length: a streamed body goes out chunked.
                new StringContent(JsonSerializer.Serialize(body, JsonOptions), System.Text.Encoding.UTF8, "application/json"),
                ct
            )
            .ConfigureAwait(false);
        var answer = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        _status.TryRemove($"{title.MediaType}:{tmdbId}", out _);

        if (response.IsSuccessStatusCode)
        {
            log.LogInformation(
                "Gelato: requested {Name} ({Type} {Tmdb}{Seasons}) in Seerr for {User} (Seerr user {SeerrUser})",
                title.Name,
                title.MediaType,
                tmdbId,
                body.Seasons is { } s ? $", seasons {string.Join(',', s)}" : "",
                user.Username,
                seerrUserId?.ToString() ?? "API key owner"
            );
            return (true, $"{title.Name} was requested.");
        }

        var message = SeerrMessage(answer) ?? $"Seerr answered {(int)response.StatusCode}.";
        log.LogWarning("Gelato: Seerr refused {Name} ({Status}): {Message}", title.Name, (int)response.StatusCode, message);
        return (false, message);
    }

    private async Task<List<int>> OpenSeasonsAsync(int tmdbId, CancellationToken ct)
    {
        var media = await GetMediaAsync("tv", tmdbId, ct, fresh: true).ConfigureAwait(false);
        var taken = media?.MediaInfo?.Seasons?
            .Where(s => s.Status is not (int)MediaStatus.Unknown and not (int)MediaStatus.Deleted)
            .Select(s => s.SeasonNumber)
            .ToHashSet() ?? [];
        foreach (var request in media?.MediaInfo?.Requests ?? [])
        {
            if (request.Status is 3) // declined
                continue;
            foreach (var s in request.Seasons ?? [])
                taken.Add(s.SeasonNumber);
        }

        return media?.Seasons?
            .Select(s => s.SeasonNumber)
            .Where(n => n > 0 && !taken.Contains(n))
            .ToList() ?? [];
    }

    /// <summary>The Seerr user Seerr imported from this Jellyfin user, or null for the key's owner.</summary>
    private async Task<int?> FindSeerrUserAsync(User user, CancellationToken ct)
    {
        try
        {
            if (_users is not { } cached || DateTime.UtcNow - cached.At > UsersTtl)
            {
                using var response = await SendAsync(HttpMethod.Get, "api/v1/user?take=1000&skip=0", null, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return null;
                var page = await response.Content.ReadFromJsonAsync<UserPage>(JsonOptions, ct).ConfigureAwait(false);
                _users = cached = (DateTime.UtcNow, page?.Results ?? []);
            }

            var wanted = user.Id.ToString("N");
            return cached.Users.FirstOrDefault(u =>
                    (Guid.TryParse(u.JellyfinUserId, out var id) && id.ToString("N") == wanted)
                    || string.Equals(u.JellyfinUsername, user.Username, StringComparison.OrdinalIgnoreCase)
                )
                ?.Id;
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException)
        {
            log.LogDebug(ex, "Gelato: Seerr user lookup failed");
            return null;
        }
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken ct)
    {
        var cfg = GelatoPlugin.Instance!.Configuration;
        var request = new HttpRequestMessage(method, $"{cfg.SeerrUrl.Trim().TrimEnd('/')}/{path}") { Content = content };
        request.Headers.Add("X-Api-Key", cfg.SeerrApiKey.Trim());
        var client = httpClientFactory.CreateClient(nameof(SeerrRequests));
        client.Timeout = TimeSpan.FromSeconds(15);
        return client.SendAsync(request, ct);
    }

    private static string? SeerrMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                ? m.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed class RequestBody
    {
        public string MediaType { get; set; } = "";
        public int MediaId { get; set; }
        public List<int>? Seasons { get; set; }
        public int? UserId { get; set; }
    }

    private sealed class UserPage
    {
        public List<SeerrUser>? Results { get; set; }
    }

    private sealed class SeerrUser
    {
        public int Id { get; set; }
        public string? JellyfinUserId { get; set; }
        public string? JellyfinUsername { get; set; }
    }

    /// <summary>Seerr's /api/v1/movie/{id} or /api/v1/tv/{id} (the parts used here).</summary>
    public sealed class SeerrMedia
    {
        public List<SeerrSeason>? Seasons { get; set; }
        public SeerrMediaInfo? MediaInfo { get; set; }
    }

    public sealed class SeerrSeason
    {
        public int SeasonNumber { get; set; }
        public string? Name { get; set; }
        public int EpisodeCount { get; set; }
    }

    public sealed class SeerrMediaInfo
    {
        public int Status { get; set; }
        public List<SeerrSeasonStatus>? Seasons { get; set; }
        public List<SeerrRequest>? Requests { get; set; }
    }

    public sealed class SeerrSeasonStatus
    {
        public int SeasonNumber { get; set; }
        public int Status { get; set; }
    }

    public sealed class SeerrRequest
    {
        public int Status { get; set; }
        public List<SeerrSeasonStatus>? Seasons { get; set; }
    }
}
