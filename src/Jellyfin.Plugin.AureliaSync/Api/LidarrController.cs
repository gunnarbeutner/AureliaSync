using System;
using System.Linq;
using System.Net.Http;
using System.Net.Mime;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AureliaSync.Api.Models;
using Jellyfin.Plugin.AureliaSync.Lidarr;
using Jellyfin.Plugin.AureliaSync.Storage;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.AureliaSync.Api;

/// <summary>
/// Authenticated, user-scoped music acquisition API backed by the administrator's Lidarr instance.
/// </summary>
[ApiController]
[Route("AureliaSync/v1/lidarr")]
[Authorize]
[Produces(MediaTypeNames.Application.Json)]
public sealed class LidarrController : ControllerBase
{
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(3);
    private readonly SyncRuntime _runtime;
    private readonly LidarrClient _lidarr;
    private readonly LidarrAccessPolicy _accessPolicy;
    private readonly LidarrRequestCoordinator _coordinator;

    /// <summary>Initializes a new instance of the <see cref="LidarrController"/> class.</summary>
    /// <param name="runtime">Shared plugin runtime.</param>
    /// <param name="lidarr">Lidarr gateway.</param>
    /// <param name="accessPolicy">Request permission boundary.</param>
    /// <param name="coordinator">Request lifecycle coordinator.</param>
    public LidarrController(
        SyncRuntime runtime,
        LidarrClient lidarr,
        LidarrAccessPolicy accessPolicy,
        LidarrRequestCoordinator coordinator)
    {
        _runtime = runtime;
        _lidarr = lidarr;
        _accessPolicy = accessPolicy;
        _coordinator = coordinator;
    }

    /// <summary>Reports whether Lidarr is configured, reachable, and available to this user.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Capability status without secrets or filesystem paths.</returns>
    [HttpGet("status")]
    [ProducesResponseType(typeof(LidarrStatusResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<LidarrStatusResponse>> GetStatus(CancellationToken cancellationToken)
    {
        if (User.GetUserId() is not { } userId)
        {
            return Forbid();
        }

        var configuration = Plugin.Instance?.Configuration;
        var enabled = configuration?.LidarrEnabled == true;
        var configured = enabled
            && !string.IsNullOrWhiteSpace(configuration?.LidarrBaseUrl)
            && !string.IsNullOrWhiteSpace(configuration.LidarrApiKey)
            && configuration.LidarrRootFolderId > 0
            && configuration.LidarrQualityProfileId > 0
            && configuration.LidarrMetadataProfileId > 0;
        var response = new LidarrStatusResponse
        {
            Enabled = enabled,
            Configured = configured,
            CanRequest = _accessPolicy.CanRequest(userId)
        };

        if (!configured)
        {
            response.Message = enabled
                ? "Lidarr needs a URL, API key, root folder, quality profile, and metadata profile."
                : "Lidarr integration is disabled by the server administrator.";
            return response;
        }

        try
        {
            response.Version = await _lidarr.GetVersionAsync(cancellationToken).ConfigureAwait(false);
            response.Healthy = true;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            response.Message = ex is TaskCanceledException
                ? "Lidarr did not respond in time."
                : "AureliaSync could not reach Lidarr.";
        }

        return response;
    }

    /// <summary>Tests Lidarr credentials and returns named choices for the administrator setup page.</summary>
    /// <param name="request">Unsaved connection details from the setup form.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Connected version, root folders, and profiles without returning the API key.</returns>
    [HttpPost("admin/setup-options")]
    [Authorize(Policy = Policies.RequiresElevation)]
    [ProducesResponseType(typeof(LidarrSetupOptionsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status502BadGateway)]
    public async Task<ActionResult<LidarrSetupOptionsResponse>> GetSetupOptions(
        [FromBody] LidarrSetupRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.BaseUrl) || string.IsNullOrWhiteSpace(request.ApiKey))
        {
            return BadRequest("Enter a Lidarr URL and API key first.");
        }

        try
        {
            return Ok(await _lidarr.GetSetupOptionsAsync(
                request.BaseUrl,
                request.ApiKey,
                cancellationToken).ConfigureAwait(false));
        }
        catch (InvalidOperationException)
        {
            return BadRequest("The Lidarr URL or API key is invalid.");
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or TaskCanceledException)
        {
            return StatusCode(
                StatusCodes.Status502BadGateway,
                "Could not connect to Lidarr. Check the URL, API key, and network access.");
        }
    }

    /// <summary>Searches Lidarr's metadata providers for albums.</summary>
    /// <param name="query">Album, artist, or MusicBrainz search term.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>At most fifty projected albums.</returns>
    [HttpGet("search")]
    [ProducesResponseType(typeof(System.Collections.Generic.IReadOnlyList<LidarrAlbumSearchResult>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<System.Collections.Generic.IReadOnlyList<LidarrAlbumSearchResult>>> Search(
        [FromQuery] string query,
        CancellationToken cancellationToken)
    {
        if (User.GetUserId() is not { } userId || !_accessPolicy.CanRequest(userId))
        {
            return Forbid();
        }

        query = query?.Trim() ?? string.Empty;
        if (query.Length is < 2 or > 100)
        {
            return BadRequest("Search terms must be between 2 and 100 characters.");
        }

        try
        {
            return Ok(await _lidarr.SearchAlbumsAsync(query, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, "Lidarr search is temporarily unavailable.");
        }
    }

    /// <summary>Lists albums belonging to one exact MusicBrainz artist.</summary>
    /// <param name="foreignArtistId">MusicBrainz artist UUID.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The artist's projected Lidarr album catalog.</returns>
    [HttpGet("artists/{foreignArtistId}/albums")]
    [ProducesResponseType(typeof(System.Collections.Generic.IReadOnlyList<LidarrAlbumSearchResult>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<System.Collections.Generic.IReadOnlyList<LidarrAlbumSearchResult>>> ArtistAlbums(
        string foreignArtistId,
        CancellationToken cancellationToken)
    {
        if (User.GetUserId() is not { } userId || !_accessPolicy.CanRequest(userId))
        {
            return Forbid();
        }

        if (!Guid.TryParse(foreignArtistId, out var artistId) || artistId.Equals(Guid.Empty))
        {
            return BadRequest("foreignArtistId must be a MusicBrainz artist UUID.");
        }

        try
        {
            return Ok(await _lidarr.GetArtistAlbumsAsync(
                artistId.ToString("D"),
                cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
        {
            return StatusCode(StatusCodes.Status502BadGateway, "Lidarr albums are temporarily unavailable.");
        }
    }

    /// <summary>Requests one exact MusicBrainz release group.</summary>
    /// <param name="request">Exact identifier and retry key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The durable request state.</returns>
    [HttpPost("requests")]
    [ProducesResponseType(typeof(LidarrRequestResponse), StatusCodes.Status202Accepted)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<LidarrRequestResponse>> CreateRequest(
        [FromBody] CreateLidarrRequest request,
        CancellationToken cancellationToken)
    {
        if (User.GetUserId() is not { } userId || !_accessPolicy.CanRequest(userId))
        {
            return Forbid();
        }

        if (!Guid.TryParse(request.ForeignAlbumId, out var albumId) || albumId.Equals(Guid.Empty))
        {
            return BadRequest("foreignAlbumId must be a MusicBrainz release-group UUID.");
        }

        if (request.IdempotencyKey.Any(char.IsControl))
        {
            return BadRequest("idempotencyKey contains invalid characters.");
        }

        if (await _runtime.WaitAsync(ReadyTimeout, cancellationToken).ConfigureAwait(false)
            is SyncDatabaseHealth.Starting or SyncDatabaseHealth.Unavailable)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "AureliaSync storage is unavailable.");
        }

        try
        {
            var record = await _coordinator.CreateAsync(
                userId,
                albumId.ToString("D"),
                request.IdempotencyKey,
                cancellationToken).ConfigureAwait(false);
            return Accepted(LidarrRequestResponse.From(record));
        }
        catch (InvalidOperationException ex)
        {
            if (string.Equals(ex.Message, "The daily music request limit has been reached.", StringComparison.Ordinal))
            {
                Response.Headers.RetryAfter = "3600";
                return StatusCode(StatusCodes.Status429TooManyRequests, ex.Message);
            }

            return BadRequest(ex.Message);
        }
    }

    /// <summary>Lists and refreshes the calling user's requests.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Newest requests first.</returns>
    [HttpGet("requests")]
    [ProducesResponseType(typeof(LidarrRequestListResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public async Task<ActionResult<LidarrRequestListResponse>> ListRequests(CancellationToken cancellationToken)
    {
        if (User.GetUserId() is not { } userId || !_accessPolicy.CanRequest(userId))
        {
            return Forbid();
        }

        if (await _runtime.WaitAsync(ReadyTimeout, cancellationToken).ConfigureAwait(false)
            is SyncDatabaseHealth.Starting or SyncDatabaseHealth.Unavailable)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, "AureliaSync storage is unavailable.");
        }

        var records = await _coordinator.ListAndReconcileAsync(userId, cancellationToken).ConfigureAwait(false);
        return new LidarrRequestListResponse
        {
            Items = records.Select(LidarrRequestResponse.From).ToList()
        };
    }

    /// <summary>Returns one request owned by the calling user.</summary>
    /// <param name="requestId">Request UUID.</param>
    /// <returns>The request, or 410 when it is absent or belongs to another user.</returns>
    [HttpGet("requests/{requestId}")]
    [ProducesResponseType(typeof(LidarrRequestResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status410Gone)]
    public ActionResult<LidarrRequestResponse> GetAcquisitionRequest(string requestId)
    {
        if (User.GetUserId() is not { } userId || !_accessPolicy.CanRequest(userId))
        {
            return Forbid();
        }

        if (!Guid.TryParse(requestId, out var parsed) || parsed.Equals(Guid.Empty))
        {
            return BadRequest("requestId must be a UUID.");
        }

        var record = _runtime.IsUsable ? _runtime.AcquisitionRequests.Find(userId, parsed) : null;
        return record is null
            ? StatusCode(StatusCodes.Status410Gone, "The request is no longer available.")
            : LidarrRequestResponse.From(record);
    }
}
