using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AureliaSync.Configuration;
using Jellyfin.Plugin.AureliaSync.Lidarr;
using Jellyfin.Plugin.AureliaSync.Storage;
using Xunit;

namespace Jellyfin.Plugin.AureliaSync.Tests;

public class LidarrSetupTests
{
    [Fact]
    public async Task SetupOptionsExposeNamesInsteadOfRequiringOpaqueIdentifiers()
    {
        var requests = new List<(string Path, string? ApiKey)>();
        var client = new LidarrClient(new StubHttpClientFactory(request =>
        {
            requests.Add((
                request.RequestUri!.AbsolutePath,
                request.Headers.TryGetValues("X-Api-Key", out var values) ? string.Join(string.Empty, values) : null));

            var json = request.RequestUri.AbsolutePath switch
            {
                "/lidarr/api/v1/system/status" => "{\"version\":\"2.14.3\"}",
                "/lidarr/api/v1/rootfolder" => "[{\"id\":2,\"path\":\"/music\"}]",
                "/lidarr/api/v1/qualityprofile" => "[{\"id\":4,\"name\":\"Lossless\"}]",
                "/lidarr/api/v1/metadataprofile" => "[{\"id\":1,\"name\":\"Standard\"}]",
                _ => throw new InvalidOperationException("Unexpected Lidarr route.")
            };
            return JsonResponse(json);
        }));

        var result = await client.GetSetupOptionsAsync(
            "https://lidarr.example/lidarr",
            "secret-key",
            CancellationToken.None);

        Assert.Equal("2.14.3", result.Version);
        Assert.Collection(result.RootFolders, item =>
        {
            Assert.Equal(2, item.Id);
            Assert.Equal("/music", item.Label);
        });
        Assert.Collection(result.QualityProfiles, item =>
        {
            Assert.Equal(4, item.Id);
            Assert.Equal("Lossless", item.Label);
        });
        Assert.Collection(result.MetadataProfiles, item =>
        {
            Assert.Equal(1, item.Id);
            Assert.Equal("Standard", item.Label);
        });
        Assert.Equal(4, requests.Count);
        Assert.All(requests, request => Assert.Equal("secret-key", request.ApiKey));
    }

    [Fact]
    public async Task SetupOptionsRejectInvalidConnectionDetailsBeforeSendingARequest()
    {
        var sent = false;
        var client = new LidarrClient(new StubHttpClientFactory(_ =>
        {
            sent = true;
            return JsonResponse("{}");
        }));

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetSetupOptionsAsync(
            "file:///music",
            "key",
            CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetSetupOptionsAsync(
            "https://lidarr.example",
            "key\nInjected: value",
            CancellationToken.None));

        Assert.False(sent);
    }

    [Fact]
    public async Task AddingANewArtistWaitsForLidarrToMaterializeTheAlbumInsteadOfPostingADuplicate()
    {
        var albumGets = 0;
        var albumPosts = 0;
        var artistRefreshObserved = false;
        var albumMonitoring = new Dictionary<int, bool>();
        var client = new LidarrClient(
            new StubHttpClientFactory(request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                var query = request.RequestUri.Query;
                if (request.Method == HttpMethod.Get && path.EndsWith("/album/lookup", StringComparison.Ordinal))
                {
                    return JsonResponse(
                        "[{\"foreignAlbumId\":\"album-mbid\",\"title\":\"HK\","
                        + "\"artist\":{\"foreignArtistId\":\"artist-mbid\",\"artistName\":\"Hong Kong Express\"}}]");
                }

                if (request.Method == HttpMethod.Get && path.EndsWith("/artist/lookup", StringComparison.Ordinal))
                {
                    return JsonResponse(
                        "[{\"foreignArtistId\":\"artist-mbid\",\"artistName\":\"Hong Kong Express\"}]");
                }

                if (request.Method == HttpMethod.Get
                    && path.EndsWith("/artist", StringComparison.Ordinal)
                    && query.Contains("mbId=", StringComparison.Ordinal))
                {
                    return JsonResponse("[]");
                }

                if (request.Method == HttpMethod.Get && path.EndsWith("/rootfolder", StringComparison.Ordinal))
                {
                    return JsonResponse("[{\"id\":1,\"path\":\"/music\"}]");
                }

                if (request.Method == HttpMethod.Post && path.EndsWith("/artist", StringComparison.Ordinal))
                {
                    var body = ReadBody(request);
                    Assert.True(body["monitored"]!.GetValue<bool>());
                    Assert.Null(body["monitor"]);
                    Assert.Equal("none", body["monitorNewItems"]!.GetValue<string>());
                    Assert.False(body["addOptions"]!["searchForMissingAlbums"]!.GetValue<bool>());
                    Assert.True(body["addOptions"]!["monitored"]!.GetValue<bool>());
                    Assert.Equal("all", body["addOptions"]!["monitor"]!.GetValue<string>());
                    Assert.Equal(
                        "album-mbid",
                        body["addOptions"]!["albumsToMonitor"]![0]!.GetValue<string>());
                    return JsonResponse(
                        "{\"id\":296,\"foreignArtistId\":\"artist-mbid\","
                        + "\"artistName\":\"Hong Kong Express\",\"qualityProfileId\":1,"
                        + "\"metadataProfileId\":3,\"path\":\"/music/Hong Kong Express\","
                        + "\"monitored\":true}");
                }

                if (request.Method == HttpMethod.Get
                    && path.EndsWith("/album", StringComparison.Ordinal)
                    && query.Contains("foreignAlbumId=", StringComparison.Ordinal))
                {
                    albumGets++;
                    return albumGets == 1
                        ? JsonResponse("[]")
                        : JsonResponse(
                            "[{\"id\":5683,\"foreignAlbumId\":\"album-mbid\",\"title\":\"HK\","
                            + "\"artistId\":296,\"monitored\":false}]");
                }

                if (request.Method == HttpMethod.Get
                    && path.EndsWith("/album", StringComparison.Ordinal)
                    && query.Contains("artistId=", StringComparison.Ordinal))
                {
                    return JsonResponse(
                        "[{\"id\":5683,\"foreignAlbumId\":\"album-mbid\",\"title\":\"HK\","
                        + "\"artistId\":296,\"monitored\":false},"
                        + "{\"id\":5684,\"foreignAlbumId\":\"other-album\",\"title\":\"Other\","
                        + "\"artistId\":296,\"monitored\":true}]");
                }

                if (request.Method == HttpMethod.Get
                    && path.EndsWith("/command", StringComparison.Ordinal)
                    && query.Contains("includeCompleted=true", StringComparison.Ordinal))
                {
                    artistRefreshObserved = true;
                    return JsonResponse(
                        "[{\"id\":41,\"name\":\"RefreshArtist\",\"status\":\"completed\","
                        + "\"body\":{\"artistIds\":[296]}}]");
                }

                if (request.Method == HttpMethod.Post && path.EndsWith("/album", StringComparison.Ordinal))
                {
                    albumPosts++;
                    return JsonResponse("{}");
                }

                if (request.Method == HttpMethod.Put && path.Contains("/album/", StringComparison.Ordinal))
                {
                    Assert.True(artistRefreshObserved);
                    var body = ReadBody(request);
                    albumMonitoring[body["id"]!.GetValue<int>()] = body["monitored"]!.GetValue<bool>();
                    return JsonResponse(body.ToJsonString());
                }

                if (request.Method == HttpMethod.Post && path.EndsWith("/command", StringComparison.Ordinal))
                {
                    return JsonResponse("{\"id\":42}");
                }

                throw new InvalidOperationException($"Unexpected Lidarr request: {request.Method} {request.RequestUri}");
            }),
            () => new PluginConfiguration
            {
                LidarrEnabled = true,
                LidarrBaseUrl = "https://lidarr.example",
                LidarrApiKey = "secret-key",
                LidarrRootFolderId = 1,
                LidarrQualityProfileId = 1,
                LidarrMetadataProfileId = 3
            });

        var result = await client.AddAlbumAsync("album-mbid", CancellationToken.None);

        Assert.Equal(296, result.LidarrArtistId);
        Assert.Equal(5683, result.LidarrAlbumId);
        Assert.Equal(42, result.LidarrCommandId);
        Assert.Equal(2, albumGets);
        Assert.Equal(0, albumPosts);
        Assert.Equal(2, albumMonitoring.Count);
        Assert.True(albumMonitoring[5683]);
        Assert.False(albumMonitoring[5684]);
    }

    [Fact]
    public async Task AddingAnAlbumToAnExistingArtistPreservesOtherAlbumChoicesAndMonitorsTheArtist()
    {
        var queriedAllArtistAlbums = false;
        var albumMonitoring = new Dictionary<int, bool>();
        var artistWasMonitored = false;
        var client = new LidarrClient(
            new StubHttpClientFactory(request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                var query = request.RequestUri.Query;
                if (request.Method == HttpMethod.Get && path.EndsWith("/album/lookup", StringComparison.Ordinal))
                {
                    return JsonResponse(
                        "[{\"foreignAlbumId\":\"album-mbid\",\"title\":\"Requested\","
                        + "\"artist\":{\"foreignArtistId\":\"artist-mbid\",\"artistName\":\"Existing Artist\"}}]");
                }

                if (request.Method == HttpMethod.Get
                    && path.EndsWith("/artist", StringComparison.Ordinal)
                    && query.Contains("mbId=", StringComparison.Ordinal))
                {
                    return JsonResponse(
                        "[{\"id\":10,\"foreignArtistId\":\"artist-mbid\","
                        + "\"artistName\":\"Existing Artist\",\"monitored\":false}]");
                }

                if (request.Method == HttpMethod.Get
                    && path.EndsWith("/album", StringComparison.Ordinal)
                    && query.Contains("foreignAlbumId=", StringComparison.Ordinal))
                {
                    return JsonResponse(
                        "[{\"id\":20,\"foreignAlbumId\":\"album-mbid\",\"title\":\"Requested\","
                        + "\"artistId\":10,\"monitored\":false}]");
                }

                if (request.Method == HttpMethod.Get
                    && path.EndsWith("/album", StringComparison.Ordinal)
                    && query.Contains("artistId=", StringComparison.Ordinal))
                {
                    queriedAllArtistAlbums = true;
                    return JsonResponse("[]");
                }

                if (request.Method == HttpMethod.Put && path.EndsWith("/album/20", StringComparison.Ordinal))
                {
                    var body = ReadBody(request);
                    albumMonitoring[20] = body["monitored"]!.GetValue<bool>();
                    return JsonResponse(body.ToJsonString());
                }

                if (request.Method == HttpMethod.Put && path.EndsWith("/artist/10", StringComparison.Ordinal))
                {
                    var body = ReadBody(request);
                    artistWasMonitored = body["monitored"]!.GetValue<bool>();
                    return JsonResponse(body.ToJsonString());
                }

                if (request.Method == HttpMethod.Post && path.EndsWith("/command", StringComparison.Ordinal))
                {
                    return JsonResponse("{\"id\":30}");
                }

                throw new InvalidOperationException($"Unexpected Lidarr request: {request.Method} {request.RequestUri}");
            }),
            () => new PluginConfiguration
            {
                LidarrEnabled = true,
                LidarrBaseUrl = "https://lidarr.example",
                LidarrApiKey = "secret-key",
                LidarrRootFolderId = 1,
                LidarrQualityProfileId = 1,
                LidarrMetadataProfileId = 3
            });

        var result = await client.AddAlbumAsync("album-mbid", CancellationToken.None);

        Assert.Equal(10, result.LidarrArtistId);
        Assert.Equal(20, result.LidarrAlbumId);
        Assert.Equal(30, result.LidarrCommandId);
        Assert.True(albumMonitoring[20]);
        Assert.True(artistWasMonitored);
        Assert.False(queriedAllArtistAlbums);
    }

    [Fact]
    public async Task ReconciliationMakesAManuallyRemovedAlbumRetryable()
    {
        var client = new LidarrClient(
            new StubHttpClientFactory(request =>
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path.EndsWith("/queue", StringComparison.Ordinal))
                {
                    return JsonResponse("{\"records\":[]}");
                }

                if (path.EndsWith("/command/42", StringComparison.Ordinal)
                    || path.EndsWith("/album/5683", StringComparison.Ordinal))
                {
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                }

                throw new InvalidOperationException($"Unexpected Lidarr request: {request.Method} {request.RequestUri}");
            }),
            () => new PluginConfiguration
            {
                LidarrEnabled = true,
                LidarrBaseUrl = "https://lidarr.example",
                LidarrApiKey = "secret-key",
                LidarrRootFolderId = 1,
                LidarrQualityProfileId = 1,
                LidarrMetadataProfileId = 3
            });

        var progress = await client.GetProgressAsync(
            new AcquisitionRequestRecord
            {
                LidarrAlbumId = 5683,
                LidarrCommandId = 42
            },
            CancellationToken.None);

        Assert.NotNull(progress);
        Assert.Equal("failed", progress!.State);
        Assert.Contains("removed from Lidarr", progress.ErrorMessage, StringComparison.Ordinal);
    }

    private static JsonObject ReadBody(HttpRequestMessage request) =>
        JsonNode.Parse(request.Content!.ReadAsStringAsync().GetAwaiter().GetResult())!.AsObject();

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };

    private sealed class StubHttpClientFactory : IHttpClientFactory
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _response;

        public StubHttpClientFactory(Func<HttpRequestMessage, HttpResponseMessage> response) =>
            _response = response;

        public HttpClient CreateClient(string name) => new(new StubHandler(_response));
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _response;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> response) =>
            _response = response;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(_response(request));
    }
}
