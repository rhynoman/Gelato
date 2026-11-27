using Gelato.Services;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Gelato.Controllers;

/// <summary>
/// The Request button on search results (Frontend/js/search-actions.js): what Seerr knows about
/// each result, and filing a request as the signed-in user. Any signed-in user may call it, as
/// they could request in Seerr themselves; the Seerr API key never leaves the server.
/// </summary>
[ApiController]
[Route("gelato/requests")]
[Authorize]
public class RequestController(SeerrRequests seerr, IUserManager userManager) : ControllerBase
{
    private const int MaxLookup = 100;

    public sealed class LookupBody
    {
        public List<string> Ids { get; set; } = [];
    }

    public sealed class RequestBody
    {
        public List<int>? Seasons { get; set; }
    }

    /// <summary>The cards' state: for each id, what it is and what Seerr says about it.</summary>
    [HttpPost("lookup")]
    public async Task<ActionResult<object>> Lookup([FromBody] LookupBody body, CancellationToken ct)
    {
        if (Disabled() is { } off)
            return off;

        var ids = body.Ids.Select(i => Guid.TryParse(i, out var g) ? g : Guid.Empty)
            .Where(g => g != Guid.Empty)
            .Distinct()
            .Take(MaxLookup)
            .ToList();

        var results = await Task.WhenAll(
                ids.Select(async id =>
                {
                    try
                    {
                        if (await seerr.ResolveAsync(id, ct).ConfigureAwait(false) is not { } title)
                            return null;

                        var media = title.TmdbId is { } tmdb
                            ? await seerr.GetMediaAsync(title.MediaType, tmdb, ct).ConfigureAwait(false)
                            : null;
                        return (object)new
                        {
                            Id = id.ToString("N"),
                            title.MediaType,
                            title.TmdbId,
                            title.IsStreamCopy,
                            title.IsDownloaded,
                            Status = media?.MediaInfo?.Status ?? (int)SeerrRequests.MediaStatus.Unknown,
                        };
                    }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                    {
                        return null;
                    }
                })
            )
            .ConfigureAwait(false);

        return Ok(results.Where(r => r is not null));
    }

    /// <summary>A series' seasons with Seerr's status of each, for the season picker.</summary>
    [HttpGet("{id}/seasons")]
    public async Task<ActionResult<object>> Seasons([FromRoute] Guid id, CancellationToken ct)
    {
        if (Disabled() is { } off)
            return off;

        if (await seerr.ResolveAsync(id, ct).ConfigureAwait(false) is not { MediaType: "tv", TmdbId: { } tmdb })
            return NotFound();

        SeerrRequests.SeerrMedia? media;
        try
        {
            media = await seerr.GetMediaAsync("tv", tmdb, ct, fresh: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return StatusCode(502, $"Seerr could not be reached: {ex.Message}");
        }
        if (media is null)
            return NotFound("Seerr doesn't know this series.");

        var statusBySeason = (media.MediaInfo?.Seasons ?? [])
            .GroupBy(s => s.SeasonNumber)
            .ToDictionary(g => g.Key, g => g.Max(s => s.Status));
        foreach (var request in media.MediaInfo?.Requests ?? [])
        {
            if (request.Status is 3) // declined
                continue;
            foreach (var s in request.Seasons ?? [])
            {
                var requested = Math.Max(s.Status, (int)SeerrRequests.MediaStatus.Pending);
                statusBySeason[s.SeasonNumber] = Math.Max(statusBySeason.GetValueOrDefault(s.SeasonNumber), requested);
            }
        }

        return Ok(
            (media.Seasons ?? [])
                .Where(s => s.SeasonNumber > 0)
                .OrderBy(s => s.SeasonNumber)
                .Select(s => new
                {
                    s.SeasonNumber,
                    Name = string.IsNullOrWhiteSpace(s.Name) ? $"Season {s.SeasonNumber}" : s.Name,
                    s.EpisodeCount,
                    Status = statusBySeason.GetValueOrDefault(s.SeasonNumber, (int)SeerrRequests.MediaStatus.Unknown),
                })
        );
    }

    /// <summary>Requests the title in Seerr as the signed-in user.</summary>
    [HttpPost("{id}")]
    public async Task<ActionResult<object>> FileRequest(
        [FromRoute] Guid id,
        [FromBody] RequestBody? body,
        CancellationToken ct
    )
    {
        if (Disabled() is { } off)
            return off;

        if (!HttpContext.TryGetUserId(out var userId) || userManager.GetUserById(userId) is not { } user)
            return Unauthorized();

        if (await seerr.ResolveAsync(id, ct).ConfigureAwait(false) is not { } title)
            return NotFound();

        try
        {
            var (ok, message) = await seerr.RequestAsync(title, user, body?.Seasons, ct).ConfigureAwait(false);
            return Ok(new { Ok = ok, Message = message });
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return Ok(new { Ok = false, Message = $"Seerr could not be reached: {ex.Message}" });
        }
    }

    private ActionResult? Disabled()
    {
        var cfg = GelatoPlugin.Instance!.Configuration;
        if (!cfg.SeerrRequestButtons)
            return NotFound("Seerr requests are turned off in Gelato's settings.");
        if (!SeerrRequests.IsConfigured(cfg))
            return StatusCode(503, "Seerr's address and API key are not set in Gelato's settings.");
        return null;
    }
}
