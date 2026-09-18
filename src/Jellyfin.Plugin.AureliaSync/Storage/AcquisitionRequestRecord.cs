using System;

namespace Jellyfin.Plugin.AureliaSync.Storage;

/// <summary>
/// Durable state for a single album acquisition request.
/// </summary>
public sealed class AcquisitionRequestRecord
{
    /// <summary>Gets or sets the request identifier.</summary>
    public Guid RequestId { get; set; }

    /// <summary>Gets or sets the owning Jellyfin user.</summary>
    public Guid UserId { get; set; }

    /// <summary>Gets or sets the caller-provided retry key.</summary>
    public string IdempotencyKey { get; set; } = string.Empty;

    /// <summary>Gets or sets the MusicBrainz release-group identifier.</summary>
    public string ForeignAlbumId { get; set; } = string.Empty;

    /// <summary>Gets or sets the MusicBrainz artist identifier.</summary>
    public string? ForeignArtistId { get; set; }

    /// <summary>Gets or sets the album title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the artist display name.</summary>
    public string ArtistName { get; set; } = string.Empty;

    /// <summary>Gets or sets Lidarr's local artist identifier.</summary>
    public int? LidarrArtistId { get; set; }

    /// <summary>Gets or sets Lidarr's local album identifier.</summary>
    public int? LidarrAlbumId { get; set; }

    /// <summary>Gets or sets the Lidarr search-command identifier.</summary>
    public int? LidarrCommandId { get; set; }

    /// <summary>Gets or sets the request state.</summary>
    public string State { get; set; } = "requested";

    /// <summary>Gets or sets download progress from zero to one.</summary>
    public double? Progress { get; set; }

    /// <summary>Gets or sets the matching Jellyfin album identifier once available.</summary>
    public string? JellyfinItemId { get; set; }

    /// <summary>Gets or sets a safe user-facing failure message.</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>Gets or sets creation time.</summary>
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Gets or sets last-update time.</summary>
    public DateTimeOffset UpdatedAt { get; set; }
}
