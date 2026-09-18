using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.AureliaSync.Storage;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Querying;

namespace Jellyfin.Plugin.AureliaSync.Lidarr;

/// <summary>
/// Owns idempotent request creation and reconciliation across Lidarr and Jellyfin.
/// </summary>
public sealed class LidarrRequestCoordinator : IDisposable
{
    private readonly SemaphoreSlim _createLock = new SemaphoreSlim(1, 1);
    private readonly SyncRuntime _runtime;
    private readonly LidarrClient _lidarr;
    private readonly IUserManager _userManager;
    private readonly ILibraryManager _libraryManager;

    /// <summary>Initializes a new instance of the <see cref="LidarrRequestCoordinator"/> class.</summary>
    /// <param name="runtime">Shared plugin runtime.</param>
    /// <param name="lidarr">Lidarr gateway.</param>
    /// <param name="userManager">Jellyfin user manager.</param>
    /// <param name="libraryManager">Jellyfin library manager.</param>
    public LidarrRequestCoordinator(
        SyncRuntime runtime,
        LidarrClient lidarr,
        IUserManager userManager,
        ILibraryManager libraryManager)
    {
        _runtime = runtime;
        _lidarr = lidarr;
        _userManager = userManager;
        _libraryManager = libraryManager;
    }

    /// <summary>Creates or returns an idempotent request.</summary>
    /// <param name="userId">Authenticated user.</param>
    /// <param name="foreignAlbumId">MusicBrainz release-group identifier.</param>
    /// <param name="idempotencyKey">Client retry key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The durable request.</returns>
    public async Task<AcquisitionRequestRecord> CreateAsync(
        Guid userId,
        string foreignAlbumId,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        await _createLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var existing = _runtime.AcquisitionRequests.FindByIdempotencyKey(userId, idempotencyKey);
            if (existing is not null)
            {
                return existing;
            }

            var sameAlbum = _runtime.AcquisitionRequests.FindByAlbum(userId, foreignAlbumId);
            if (sameAlbum is not null && !string.Equals(sameAlbum.State, "failed", StringComparison.Ordinal))
            {
                return sameAlbum;
            }

            var configuration = Plugin.Instance?.Configuration;
            var limit = Math.Max(1, configuration?.LidarrMaxRequestsPerUserPerDay ?? 10);
            if (_runtime.AcquisitionRequests.CountSince(userId, DateTimeOffset.UtcNow.AddDays(-1)) >= limit)
            {
                throw new InvalidOperationException("The daily music request limit has been reached.");
            }

            var now = DateTimeOffset.UtcNow;
            var record = new AcquisitionRequestRecord
            {
                RequestId = Guid.NewGuid(),
                UserId = userId,
                IdempotencyKey = idempotencyKey,
                ForeignAlbumId = foreignAlbumId,
                Title = "Resolving album…",
                ArtistName = "Lidarr",
                State = "requested",
                CreatedAt = now,
                UpdatedAt = now
            };
            await _runtime.AcquisitionRequests.CreateAsync(record, cancellationToken).ConfigureAwait(false);

            try
            {
                var added = await _lidarr.AddAlbumAsync(foreignAlbumId, cancellationToken).ConfigureAwait(false);
                record.ForeignArtistId = added.ForeignArtistId;
                record.Title = added.Title;
                record.ArtistName = added.ArtistName;
                record.LidarrArtistId = added.LidarrArtistId;
                record.LidarrAlbumId = added.LidarrAlbumId;
                record.LidarrCommandId = added.LidarrCommandId;
                record.State = "searching";
                record.UpdatedAt = DateTimeOffset.UtcNow;
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
            {
                record.State = "failed";
                record.ErrorMessage = ex switch
                {
                    TaskCanceledException => "Lidarr did not respond in time.",
                    HttpRequestException http when http.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                        "Lidarr rejected the configured API key.",
                    HttpRequestException http when http.StatusCode is not null =>
                        "Lidarr rejected the album request (HTTP "
                        + ((int)http.StatusCode.Value).ToString(System.Globalization.CultureInfo.InvariantCulture)
                        + ").",
                    HttpRequestException => "AureliaSync could not reach Lidarr.",
                    _ => ex.Message
                };
                record.UpdatedAt = DateTimeOffset.UtcNow;
            }

            await _runtime.AcquisitionRequests.UpdateAsync(record, cancellationToken).ConfigureAwait(false);
            return record;
        }
        finally
        {
            _createLock.Release();
        }
    }

    /// <summary>Refreshes all of a user's active requests.</summary>
    /// <param name="userId">Authenticated user.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Newest requests first.</returns>
    public async Task<IReadOnlyList<AcquisitionRequestRecord>> ListAndReconcileAsync(
        Guid userId,
        CancellationToken cancellationToken)
    {
        var records = _runtime.AcquisitionRequests.List(userId).ToList();
        var available = FindAvailableAlbums(userId);

        foreach (var record in records)
        {
            if (available.TryGetValue(record.ForeignAlbumId, out var jellyfinId))
            {
                if (!string.Equals(record.State, "available", StringComparison.Ordinal)
                    || !string.Equals(record.JellyfinItemId, jellyfinId, StringComparison.Ordinal))
                {
                    record.State = "available";
                    record.Progress = 1;
                    record.JellyfinItemId = jellyfinId;
                    record.ErrorMessage = null;
                    record.UpdatedAt = DateTimeOffset.UtcNow;
                    await _runtime.AcquisitionRequests.UpdateAsync(record, cancellationToken).ConfigureAwait(false);
                }

                continue;
            }

            if (string.Equals(record.State, "failed", StringComparison.Ordinal))
            {
                continue;
            }

            try
            {
                var progress = await _lidarr.GetProgressAsync(record, cancellationToken).ConfigureAwait(false);
                if (progress is not null
                    && (!string.Equals(progress.State, record.State, StringComparison.Ordinal)
                        || progress.Progress != record.Progress
                        || !string.Equals(progress.ErrorMessage, record.ErrorMessage, StringComparison.Ordinal)))
                {
                    record.State = progress.State;
                    record.Progress = progress.Progress;
                    record.ErrorMessage = progress.ErrorMessage;
                    record.UpdatedAt = DateTimeOffset.UtcNow;
                    await _runtime.AcquisitionRequests.UpdateAsync(record, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException)
            {
                // Preserve the last known state during a transient outage. Health is reported by
                // the status endpoint; a network failure is not evidence that the acquisition failed.
            }
        }

        return records;
    }

    private Dictionary<string, string> FindAvailableAlbums(Guid userId)
    {
        var user = _userManager.GetUserById(userId);
        if (user is null)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        var query = new InternalItemsQuery(user)
        {
            Recursive = true,
            IncludeItemTypes = new[] { BaseItemKind.MusicAlbum },
            IsVirtualItem = false,
            DtoOptions = CreateAlbumLookupDtoOptions()
        };
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (BaseItem album in _libraryManager.GetItemList(query))
        {
            if (album.ProviderIds.TryGetValue("MusicBrainzReleaseGroup", out var releaseGroup)
                && !string.IsNullOrWhiteSpace(releaseGroup))
            {
                result[releaseGroup] = album.Id.ToString("N");
            }
        }

        return result;
    }

    internal static DtoOptions CreateAlbumLookupDtoOptions()
        => new DtoOptions(false)
        {
            Fields = new[] { ItemFields.ProviderIds },
            EnableImages = false,
            EnableUserData = false
        };

    /// <inheritdoc />
    public void Dispose() => _createLock.Dispose();
}
