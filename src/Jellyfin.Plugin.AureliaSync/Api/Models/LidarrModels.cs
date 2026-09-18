using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

#pragma warning disable SA1402 // Closely related public wire models are kept together.
#pragma warning disable SA1649 // The file intentionally contains the complete Lidarr API contract.

namespace Jellyfin.Plugin.AureliaSync.Api.Models;

/// <summary>Public capability and health for the optional Lidarr integration.</summary>
public sealed class LidarrStatusResponse
{
    /// <summary>Gets or sets a value indicating whether the integration is enabled.</summary>
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    /// <summary>Gets or sets a value indicating whether all required settings are present.</summary>
    [JsonPropertyName("configured")]
    public bool Configured { get; set; }

    /// <summary>Gets or sets a value indicating whether Lidarr answered the health check.</summary>
    [JsonPropertyName("healthy")]
    public bool Healthy { get; set; }

    /// <summary>Gets or sets a value indicating whether this user may search and request.</summary>
    [JsonPropertyName("canRequest")]
    public bool CanRequest { get; set; }

    /// <summary>Gets or sets the Lidarr version when reachable.</summary>
    [JsonPropertyName("version")]
    public string? Version { get; set; }

    /// <summary>Gets or sets a safe status explanation.</summary>
    [JsonPropertyName("message")]
    public string? Message { get; set; }
}

/// <summary>Administrator-supplied credentials used only to discover safe Lidarr setup choices.</summary>
public sealed class LidarrSetupRequest
{
    /// <summary>Gets or sets the Lidarr base URL.</summary>
    [Required]
    [StringLength(2048)]
    [JsonPropertyName("baseUrl")]
    public string BaseUrl { get; set; } = string.Empty;

    /// <summary>Gets or sets the Lidarr API key. The value is never returned.</summary>
    [Required]
    [StringLength(512)]
    [JsonPropertyName("apiKey")]
    public string ApiKey { get; set; } = string.Empty;
}

/// <summary>One named Lidarr configuration choice.</summary>
public sealed class LidarrSetupOption
{
    /// <summary>Gets or sets the Lidarr identifier saved by the plugin.</summary>
    [JsonPropertyName("id")]
    public int Id { get; set; }

    /// <summary>Gets or sets the administrator-facing name or path.</summary>
    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;
}

/// <summary>Named choices discovered from a connected Lidarr server.</summary>
public sealed class LidarrSetupOptionsResponse
{
    /// <summary>Gets or sets the connected Lidarr version.</summary>
    [JsonPropertyName("version")]
    public string? Version { get; set; }

    /// <summary>Gets or sets available music root folders.</summary>
    [JsonPropertyName("rootFolders")]
    public IReadOnlyList<LidarrSetupOption> RootFolders { get; set; } = Array.Empty<LidarrSetupOption>();

    /// <summary>Gets or sets available quality profiles.</summary>
    [JsonPropertyName("qualityProfiles")]
    public IReadOnlyList<LidarrSetupOption> QualityProfiles { get; set; } = Array.Empty<LidarrSetupOption>();

    /// <summary>Gets or sets available metadata profiles.</summary>
    [JsonPropertyName("metadataProfiles")]
    public IReadOnlyList<LidarrSetupOption> MetadataProfiles { get; set; } = Array.Empty<LidarrSetupOption>();
}

/// <summary>A deliberately small projection of a Lidarr album lookup result.</summary>
public sealed class LidarrAlbumSearchResult
{
    /// <summary>Gets or sets the MusicBrainz release-group identifier.</summary>
    [JsonPropertyName("foreignAlbumId")]
    public string ForeignAlbumId { get; set; } = string.Empty;

    /// <summary>Gets or sets the MusicBrainz artist identifier.</summary>
    [JsonPropertyName("foreignArtistId")]
    public string? ForeignArtistId { get; set; }

    /// <summary>Gets or sets the album title.</summary>
    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the artist display name.</summary>
    [JsonPropertyName("artistName")]
    public string ArtistName { get; set; } = string.Empty;

    /// <summary>Gets or sets a short album description.</summary>
    [JsonPropertyName("overview")]
    public string? Overview { get; set; }

    /// <summary>Gets or sets the release year.</summary>
    [JsonPropertyName("year")]
    public int? Year { get; set; }

    /// <summary>Gets or sets a remote cover URL.</summary>
    [JsonPropertyName("imageUrl")]
    public string? ImageUrl { get; set; }
}

/// <summary>Request to acquire exactly one MusicBrainz release group.</summary>
public sealed class CreateLidarrRequest
{
    /// <summary>Gets or sets the MusicBrainz release-group identifier.</summary>
    [Required]
    [StringLength(64)]
    [JsonPropertyName("foreignAlbumId")]
    public string ForeignAlbumId { get; set; } = string.Empty;

    /// <summary>Gets or sets a stable retry key generated by the client.</summary>
    [Required]
    [StringLength(128, MinimumLength = 8)]
    [JsonPropertyName("idempotencyKey")]
    public string IdempotencyKey { get; set; } = string.Empty;
}

/// <summary>User-facing state for one acquisition request.</summary>
public sealed class LidarrRequestResponse
{
    /// <summary>Gets or sets the request identifier.</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    /// <summary>Gets or sets the MusicBrainz release-group identifier.</summary>
    [JsonPropertyName("foreignAlbumId")]
    public string ForeignAlbumId { get; set; } = string.Empty;

    /// <summary>Gets or sets the MusicBrainz artist identifier.</summary>
    [JsonPropertyName("foreignArtistId")]
    public string? ForeignArtistId { get; set; }

    /// <summary>Gets or sets the album title.</summary>
    [JsonPropertyName("title")]
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the artist display name.</summary>
    [JsonPropertyName("artistName")]
    public string ArtistName { get; set; } = string.Empty;

    /// <summary>Gets or sets the lifecycle state.</summary>
    [JsonPropertyName("state")]
    public string State { get; set; } = string.Empty;

    /// <summary>Gets or sets progress from zero to one.</summary>
    [JsonPropertyName("progress")]
    public double? Progress { get; set; }

    /// <summary>Gets or sets the Jellyfin album identifier once synchronized.</summary>
    [JsonPropertyName("jellyfinItemId")]
    public string? JellyfinItemId { get; set; }

    /// <summary>Gets or sets a safe failure explanation.</summary>
    [JsonPropertyName("errorMessage")]
    public string? ErrorMessage { get; set; }

    /// <summary>Gets or sets creation time.</summary>
    [JsonPropertyName("createdAt")]
    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Gets or sets last-update time.</summary>
    [JsonPropertyName("updatedAt")]
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Maps a durable record to the public response.</summary>
    /// <param name="record">Durable request.</param>
    /// <returns>Public projection.</returns>
    public static LidarrRequestResponse From(Storage.AcquisitionRequestRecord record) =>
        new LidarrRequestResponse
        {
            Id = record.RequestId.ToString("N"),
            ForeignAlbumId = record.ForeignAlbumId,
            ForeignArtistId = record.ForeignArtistId,
            Title = record.Title,
            ArtistName = record.ArtistName,
            State = record.State,
            Progress = record.Progress,
            JellyfinItemId = record.JellyfinItemId,
            ErrorMessage = record.ErrorMessage,
            CreatedAt = record.CreatedAt,
            UpdatedAt = record.UpdatedAt
        };
}

/// <summary>Envelope for a user's acquisition requests.</summary>
public sealed class LidarrRequestListResponse
{
    /// <summary>Gets or sets requests ordered newest first.</summary>
    [JsonPropertyName("items")]
    public IReadOnlyList<LidarrRequestResponse> Items { get; set; } = Array.Empty<LidarrRequestResponse>();
}
