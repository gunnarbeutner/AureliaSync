using System;
using System.Linq;
using Jellyfin.Data;
using Jellyfin.Database.Implementations.Enums;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.AureliaSync.Lidarr;

/// <summary>
/// Applies the administrator-configured Lidarr request permission boundary.
/// </summary>
public sealed class LidarrAccessPolicy
{
    private static readonly char[] Separators = { ',', ';', '\n', '\r', ' ' };
    private readonly IUserManager _userManager;

    /// <summary>Initializes a new instance of the <see cref="LidarrAccessPolicy"/> class.</summary>
    /// <param name="userManager">Jellyfin user manager.</param>
    public LidarrAccessPolicy(IUserManager userManager) => _userManager = userManager;

    /// <summary>Determines whether a user may search and request through Lidarr.</summary>
    /// <param name="userId">Authenticated Jellyfin user identifier.</param>
    /// <returns>True for administrators, all users when enabled, or allowlisted users.</returns>
    public bool CanRequest(Guid userId)
    {
        var configuration = Plugin.Instance?.Configuration;
        if (configuration?.LidarrEnabled != true)
        {
            return false;
        }

        var user = _userManager.GetUserById(userId);
        if (user?.HasPermission(PermissionKind.IsAdministrator) == true
            || configuration.LidarrAllowAllUsers)
        {
            return true;
        }

        return configuration.LidarrAllowedUserIds
            .Split(Separators, StringSplitOptions.RemoveEmptyEntries)
            .Any(value => Guid.TryParse(value, out var allowed) && allowed.Equals(userId));
    }
}
