namespace Jellyfin.Plugin.AureliaSync.Lidarr;

/// <summary>Result of adding an album to Lidarr.</summary>
public sealed class LidarrAddResult
{
    /// <summary>Gets or sets the release-group identifier.</summary>
    public string ForeignAlbumId { get; set; } = string.Empty;

    /// <summary>Gets or sets the artist MusicBrainz identifier.</summary>
    public string ForeignArtistId { get; set; } = string.Empty;

    /// <summary>Gets or sets the album title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Gets or sets the artist name.</summary>
    public string ArtistName { get; set; } = string.Empty;

    /// <summary>Gets or sets Lidarr's artist identifier.</summary>
    public int LidarrArtistId { get; set; }

    /// <summary>Gets or sets Lidarr's album identifier.</summary>
    public int LidarrAlbumId { get; set; }

    /// <summary>Gets or sets Lidarr's command identifier.</summary>
    public int? LidarrCommandId { get; set; }
}
