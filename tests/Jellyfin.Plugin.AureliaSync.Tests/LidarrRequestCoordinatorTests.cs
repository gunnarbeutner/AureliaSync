using Jellyfin.Plugin.AureliaSync.Lidarr;
using MediaBrowser.Model.Querying;
using Xunit;

namespace Jellyfin.Plugin.AureliaSync.Tests;

public sealed class LidarrRequestCoordinatorTests
{
    [Fact]
    public void AlbumLookupRequestsProviderIds()
    {
        var options = LidarrRequestCoordinator.CreateAlbumLookupDtoOptions();

        Assert.Contains(ItemFields.ProviderIds, options.Fields);
        Assert.False(options.EnableImages);
        Assert.False(options.EnableUserData);
    }
}
