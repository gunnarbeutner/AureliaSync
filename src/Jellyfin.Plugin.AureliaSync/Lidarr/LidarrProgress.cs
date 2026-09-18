namespace Jellyfin.Plugin.AureliaSync.Lidarr;

/// <summary>State evidence returned by Lidarr.</summary>
/// <param name="State">Mapped state.</param>
/// <param name="Progress">Progress from zero to one.</param>
/// <param name="ErrorMessage">Safe user-facing error.</param>
public sealed record LidarrProgress(string State, double? Progress, string? ErrorMessage);
