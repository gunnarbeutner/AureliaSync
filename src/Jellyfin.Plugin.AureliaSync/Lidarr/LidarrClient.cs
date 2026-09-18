using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.AureliaSync.Api.Models;

namespace Jellyfin.Plugin.AureliaSync.Lidarr;

/// <summary>
/// Narrow, server-side Lidarr gateway. It deliberately exposes no generic proxy operation.
/// </summary>
public sealed class LidarrClient
{
    private const string ClientName = "AureliaSync.Lidarr";
    private const int AlbumMaterializationAttempts = 21;
    private const int ArtistRefreshAttempts = 61;
    private static readonly TimeSpan AlbumMaterializationDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ArtistRefreshDelay = TimeSpan.FromMilliseconds(500);
    private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly Func<Configuration.PluginConfiguration> _configuration;

    /// <summary>Initializes a new instance of the <see cref="LidarrClient"/> class.</summary>
    /// <param name="httpClientFactory">HTTP client factory.</param>
    /// <param name="configuration">Optional dynamic configuration source, primarily for isolated hosts and tests.</param>
    public LidarrClient(
        IHttpClientFactory httpClientFactory,
        Func<Configuration.PluginConfiguration>? configuration = null)
    {
        _httpClientFactory = httpClientFactory;
        _configuration = configuration ?? CurrentConfiguration;
    }

    /// <summary>Checks connectivity and returns Lidarr's version.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Lidarr version.</returns>
    public async Task<string?> GetVersionAsync(CancellationToken cancellationToken)
    {
        var status = await GetNodeAsync("system/status", cancellationToken).ConfigureAwait(false);
        return Text(status, "version");
    }

    /// <summary>Tests administrator-supplied credentials and discovers named setup choices.</summary>
    /// <param name="baseUrl">Lidarr base URL.</param>
    /// <param name="apiKey">Lidarr API key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Connected version, root folders, and profile choices.</returns>
    public async Task<LidarrSetupOptionsResponse> GetSetupOptionsAsync(
        string baseUrl,
        string apiKey,
        CancellationToken cancellationToken)
    {
        var status = await GetNodeAsync("system/status", baseUrl, apiKey, cancellationToken).ConfigureAwait(false);
        var roots = await GetNodeAsync("rootfolder", baseUrl, apiKey, cancellationToken).ConfigureAwait(false);
        var qualityProfiles = await GetNodeAsync("qualityprofile", baseUrl, apiKey, cancellationToken)
            .ConfigureAwait(false);
        var metadataProfiles = await GetNodeAsync("metadataprofile", baseUrl, apiKey, cancellationToken)
            .ConfigureAwait(false);

        return new LidarrSetupOptionsResponse
        {
            Version = Text(status, "version"),
            RootFolders = ProjectSetupOptions(roots, "path"),
            QualityProfiles = ProjectSetupOptions(qualityProfiles, "name"),
            MetadataProfiles = ProjectSetupOptions(metadataProfiles, "name")
        };
    }

    /// <summary>Looks up albums without exposing Lidarr's internal model.</summary>
    /// <param name="query">User-entered search term.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Projected search results.</returns>
    public async Task<IReadOnlyList<LidarrAlbumSearchResult>> SearchAlbumsAsync(
        string query,
        CancellationToken cancellationToken)
    {
        var node = await GetNodeAsync(
            "album/lookup?term=" + Uri.EscapeDataString(query),
            cancellationToken).ConfigureAwait(false);
        if (node is not JsonArray array)
        {
            return Array.Empty<LidarrAlbumSearchResult>();
        }

        return array.OfType<JsonObject>()
            .Select(ProjectAlbum)
            .Where(result => !string.IsNullOrWhiteSpace(result.ForeignAlbumId))
            .Take(50)
            .ToList();
    }

    /// <summary>Returns Lidarr's album catalog for one exact MusicBrainz artist.</summary>
    /// <param name="foreignArtistId">MusicBrainz artist identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Projected albums.</returns>
    public async Task<IReadOnlyList<LidarrAlbumSearchResult>> GetArtistAlbumsAsync(
        string foreignArtistId,
        CancellationToken cancellationToken)
    {
        var artist = await FindExistingAsync("artist?mbId=", foreignArtistId, cancellationToken)
            .ConfigureAwait(false);
        JsonArray? albums = null;
        if (artist is not null && Integer(artist, "id") is { } artistId)
        {
            albums = await GetNodeAsync(
                "album?artistId=" + artistId.ToString(CultureInfo.InvariantCulture),
                cancellationToken).ConfigureAwait(false) as JsonArray;
        }
        else
        {
            artist = await LookupExactArtistAsync(foreignArtistId, cancellationToken).ConfigureAwait(false);
            albums = artist?["albums"] as JsonArray;
        }

        if (albums is not null)
        {
            return albums.OfType<JsonObject>()
                .Select(ProjectAlbum)
                .Where(result => !string.IsNullOrWhiteSpace(result.ForeignAlbumId))
                .OrderByDescending(result => result.Year)
                .ToList();
        }

        var artistName = Text(artist, "artistName");
        if (string.IsNullOrWhiteSpace(artistName))
        {
            return Array.Empty<LidarrAlbumSearchResult>();
        }

        var searched = await SearchAlbumsAsync(artistName, cancellationToken).ConfigureAwait(false);
        return searched
            .Where(album => string.Equals(album.ForeignArtistId, foreignArtistId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(album => album.Year)
            .ToList();
    }

    /// <summary>Adds or monitors an exact MusicBrainz release group and starts a search.</summary>
    /// <param name="foreignAlbumId">MusicBrainz release-group identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Lidarr identifiers and display metadata.</returns>
    public async Task<LidarrAddResult> AddAlbumAsync(string foreignAlbumId, CancellationToken cancellationToken)
    {
        var lookup = await LookupExactAlbumAsync(foreignAlbumId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Lidarr could not find that MusicBrainz release group.");

        var artistObject = lookup["artist"] as JsonObject
            ?? throw new InvalidOperationException("Lidarr returned an album without an artist.");
        var foreignArtistId = Text(artistObject, "foreignArtistId") ?? Text(artistObject, "mbId")
            ?? throw new InvalidOperationException("Lidarr returned an artist without a MusicBrainz identifier.");

        var artist = await FindExistingAsync("artist?mbId=", foreignArtistId, cancellationToken).ConfigureAwait(false);
        var addedArtist = false;
        if (artist is null)
        {
            var artistLookup = await LookupExactArtistAsync(foreignArtistId, cancellationToken).ConfigureAwait(false)
                ?? artistObject.DeepClone() as JsonObject
                ?? throw new InvalidOperationException("Lidarr could not resolve the album artist.");
            await ApplyArtistDefaultsAsync(artistLookup, foreignAlbumId, cancellationToken).ConfigureAwait(false);
            artist = await SendObjectAsync(HttpMethod.Post, "artist", artistLookup, cancellationToken)
                .ConfigureAwait(false);
            addedArtist = true;
        }

        var artistId = Integer(artist, "id")
            ?? throw new InvalidOperationException("Lidarr did not return an artist identifier.");
        var album = await FindExistingAsync(
            "album?foreignAlbumId=",
            foreignAlbumId,
            cancellationToken).ConfigureAwait(false);

        // Adding an artist materialises its albums asynchronously. An immediate GET can legitimately
        // be empty even though Lidarr has already accepted the artist and is creating the album. Wait
        // for that work before attempting the compatibility fallback below.
        if (album is null && addedArtist)
        {
            album = await WaitForExistingAlbumAsync(foreignAlbumId, cancellationToken).ConfigureAwait(false);
        }

        // Adding an artist normally materialises all of its albums. If this Lidarr version has not
        // done so, create the exact lookup result explicitly rather than broadening the request. Use
        // the persisted artist object, not the lookup placeholder whose profile IDs and path are zero.
        if (album is null)
        {
            lookup["artistId"] = artistId;
            lookup["artist"] = artist.DeepClone();
            lookup["monitored"] = true;
            try
            {
                album = await SendObjectAsync(HttpMethod.Post, "album", lookup, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                // Lidarr can win the race between our final GET and POST and answer "already added".
                // Treat that as success only when a refetch proves the exact release group now exists.
                album = await WaitForExistingAlbumAsync(foreignAlbumId, cancellationToken).ConfigureAwait(false);
                if (album is null)
                {
                    throw;
                }
            }
        }

        if (addedArtist)
        {
            // Lidarr's add-artist refresh rewrites the freshly materialised album rows. Wait for
            // that command before applying the final selection or it can reset the requested album.
            await WaitForArtistRefreshAsync(artistId, cancellationToken).ConfigureAwait(false);
            album = await ApplyNewArtistAlbumMonitoringAsync(
                artistId,
                foreignAlbumId,
                album,
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            album = await SetAlbumMonitoredAsync(album, true, cancellationToken).ConfigureAwait(false);
        }

        // An album can be monitored while its parent artist is not. Lidarr will then omit it from
        // normal monitoring, so make the parent active too. For an existing artist this changes no
        // album selections. For an artist created above, the explicit `albumsToMonitor` add option
        // plus the album updates ensure that activating the artist cannot select its discography.
        if (Boolean(artist, "monitored") != true)
        {
            artist["monitored"] = true;
            artist = await SendObjectAsync(
                HttpMethod.Put,
                "artist/" + artistId.ToString(CultureInfo.InvariantCulture),
                artist,
                cancellationToken).ConfigureAwait(false);
        }

        var albumId = Integer(album, "id")
            ?? throw new InvalidOperationException("Lidarr did not return an album identifier.");

        var command = new JsonObject
        {
            ["name"] = "AlbumSearch",
            ["albumIds"] = new JsonArray(albumId)
        };
        var commandResult = await SendObjectAsync(HttpMethod.Post, "command", command, cancellationToken)
            .ConfigureAwait(false);

        return new LidarrAddResult
        {
            ForeignAlbumId = foreignAlbumId,
            ForeignArtistId = foreignArtistId,
            Title = Text(album, "title") ?? Text(lookup, "title") ?? "Unknown Album",
            ArtistName = Text(artist, "artistName") ?? Text(artistObject, "artistName") ?? "Unknown Artist",
            LidarrArtistId = artistId,
            LidarrAlbumId = albumId,
            LidarrCommandId = Integer(commandResult, "id")
        };
    }

    /// <summary>Reads the current queue/command/album state for a request.</summary>
    /// <param name="record">Durable request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A state update, or null when Lidarr has no newer evidence.</returns>
    public async Task<LidarrProgress?> GetProgressAsync(
        Storage.AcquisitionRequestRecord record,
        CancellationToken cancellationToken)
    {
        if (record.LidarrAlbumId is not { } albumId)
        {
            return null;
        }

        var queue = await GetNodeAsync("queue?includeUnknownArtistItems=true&pageSize=100", cancellationToken)
            .ConfigureAwait(false);
        var queueRecords = queue?["records"] as JsonArray;
        var queued = queueRecords?.OfType<JsonObject>()
            .FirstOrDefault(item => Integer(item, "albumId") == albumId);
        if (queued is not null)
        {
            var size = Number(queued, "size");
            var left = Number(queued, "sizeleft");
            var progress = size is > 0 && left is not null
                ? Math.Clamp((size.Value - left.Value) / size.Value, 0, 1)
                : (double?)null;
            return new LidarrProgress("downloading", progress, null);
        }

        if (record.LidarrCommandId is { } commandId)
        {
            JsonNode? command = null;
            try
            {
                command = await GetNodeAsync(
                    "command/" + commandId.ToString(CultureInfo.InvariantCulture),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                // Lidarr prunes old command history. The album itself is the durable source of truth.
            }

            var status = Text(command, "status");
            if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase))
            {
                return new LidarrProgress("failed", null, "Lidarr could not complete the album search.");
            }

            if (string.Equals(status, "queued", StringComparison.OrdinalIgnoreCase)
                || string.Equals(status, "started", StringComparison.OrdinalIgnoreCase))
            {
                return new LidarrProgress("searching", null, null);
            }
        }

        JsonNode? album;
        try
        {
            album = await GetNodeAsync(
                "album/" + albumId.ToString(CultureInfo.InvariantCulture),
                cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return new LidarrProgress(
                "failed",
                null,
                "The album was removed from Lidarr. Retry the album request to add it again.");
        }

        var statistics = album?["statistics"];
        if ((Integer(statistics, "trackFileCount") ?? 0) > 0
            || (Number(statistics, "percentOfTracks") ?? 0) >= 100)
        {
            return new LidarrProgress("waitingForJellyfin", 1, null);
        }

        return new LidarrProgress("queued", null, null);
    }

    private static LidarrAlbumSearchResult ProjectAlbum(JsonObject album)
    {
        var artist = album["artist"];
        var releaseDate = Text(album, "releaseDate");
        var year = DateTimeOffset.TryParse(releaseDate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date)
            ? date.Year
            : Integer(album, "year");
        var images = album["images"] as JsonArray;
        var image = images?.OfType<JsonObject>()
            .FirstOrDefault(item => string.Equals(Text(item, "coverType"), "cover", StringComparison.OrdinalIgnoreCase));

        return new LidarrAlbumSearchResult
        {
            ForeignAlbumId = Text(album, "foreignAlbumId") ?? string.Empty,
            ForeignArtistId = Text(artist, "foreignArtistId") ?? Text(artist, "mbId"),
            Title = Text(album, "title") ?? "Unknown Album",
            ArtistName = Text(artist, "artistName") ?? "Unknown Artist",
            Overview = Text(album, "overview"),
            Year = year,
            ImageUrl = Text(image, "remoteUrl") ?? Text(image, "url")
        };
    }

    private async Task<JsonObject?> LookupExactAlbumAsync(string id, CancellationToken cancellationToken)
    {
        var node = await GetNodeAsync("album/lookup?term=lidarr:" + Uri.EscapeDataString(id), cancellationToken)
            .ConfigureAwait(false);
        return (node as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(item => string.Equals(Text(item, "foreignAlbumId"), id, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<JsonObject?> LookupExactArtistAsync(string id, CancellationToken cancellationToken)
    {
        var node = await GetNodeAsync("artist/lookup?term=lidarr:" + Uri.EscapeDataString(id), cancellationToken)
            .ConfigureAwait(false);
        return (node as JsonArray)?.OfType<JsonObject>()
            .FirstOrDefault(item => string.Equals(
                Text(item, "foreignArtistId") ?? Text(item, "mbId"),
                id,
                StringComparison.OrdinalIgnoreCase));
    }

    private async Task<JsonObject?> FindExistingAsync(
        string routePrefix,
        string id,
        CancellationToken cancellationToken)
    {
        var node = await GetNodeAsync(routePrefix + Uri.EscapeDataString(id), cancellationToken)
            .ConfigureAwait(false);
        return node switch
        {
            JsonObject objectResult => objectResult,
            JsonArray array => array.OfType<JsonObject>().FirstOrDefault(),
            _ => null
        };
    }

    private async Task<JsonObject?> WaitForExistingAlbumAsync(
        string foreignAlbumId,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < AlbumMaterializationAttempts; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(AlbumMaterializationDelay, cancellationToken).ConfigureAwait(false);
            }

            var album = await FindExistingAsync(
                "album?foreignAlbumId=",
                foreignAlbumId,
                cancellationToken).ConfigureAwait(false);
            if (album is not null)
            {
                return album;
            }
        }

        return null;
    }

    private async Task WaitForArtistRefreshAsync(int artistId, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < ArtistRefreshAttempts; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(ArtistRefreshDelay, cancellationToken).ConfigureAwait(false);
            }

            var node = await GetNodeAsync("command?includeCompleted=true", cancellationToken)
                .ConfigureAwait(false);
            var refresh = (node as JsonArray)?.OfType<JsonObject>()
                .Where(item => string.Equals(Text(item, "name"), "RefreshArtist", StringComparison.OrdinalIgnoreCase))
                .FirstOrDefault(item => (item["body"]?["artistIds"] as JsonArray)?
                    .Any(id => id?.GetValue<int?>() == artistId) == true);
            if (refresh is null)
            {
                continue;
            }

            var status = Text(refresh, "status");
            if (string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Lidarr could not refresh the newly added artist.");
            }
        }

        throw new InvalidOperationException("Lidarr did not finish refreshing the newly added artist in time.");
    }

    private async Task<JsonObject> ApplyNewArtistAlbumMonitoringAsync(
        int artistId,
        string requestedForeignAlbumId,
        JsonObject requestedAlbum,
        CancellationToken cancellationToken)
    {
        var node = await GetNodeAsync(
            "album?artistId=" + artistId.ToString(CultureInfo.InvariantCulture),
            cancellationToken).ConfigureAwait(false);
        var albums = (node as JsonArray)?.OfType<JsonObject>().ToList() ?? new List<JsonObject>();
        JsonObject? updatedRequestedAlbum = null;

        foreach (var candidate in albums)
        {
            var isRequested = string.Equals(
                Text(candidate, "foreignAlbumId"),
                requestedForeignAlbumId,
                StringComparison.OrdinalIgnoreCase);
            if (isRequested || Boolean(candidate, "monitored") == true)
            {
                var updated = await SetAlbumMonitoredAsync(candidate, isRequested, cancellationToken)
                    .ConfigureAwait(false);
                if (isRequested)
                {
                    updatedRequestedAlbum = updated;
                }
            }
        }

        // The artist refresh can still be filling the full album list after the exact album became
        // addressable. Always update the exact object if the all-albums response did not include it.
        if (updatedRequestedAlbum is null)
        {
            updatedRequestedAlbum = await SetAlbumMonitoredAsync(
                requestedAlbum,
                true,
                cancellationToken).ConfigureAwait(false);
        }

        return updatedRequestedAlbum;
    }

    private async Task<JsonObject> SetAlbumMonitoredAsync(
        JsonObject album,
        bool monitored,
        CancellationToken cancellationToken)
    {
        var albumId = Integer(album, "id")
            ?? throw new InvalidOperationException("Lidarr did not return an album identifier.");
        album["monitored"] = monitored;
        return await SendObjectAsync(
            HttpMethod.Put,
            "album/" + albumId.ToString(CultureInfo.InvariantCulture),
            album,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task ApplyArtistDefaultsAsync(
        JsonObject artist,
        string requestedForeignAlbumId,
        CancellationToken cancellationToken)
    {
        var configuration = Configuration();
        var roots = await GetNodeAsync("rootfolder", cancellationToken).ConfigureAwait(false) as JsonArray;
        var root = roots?.OfType<JsonObject>()
            .FirstOrDefault(item => Integer(item, "id") == configuration.LidarrRootFolderId);
        var path = Text(root, "path")
            ?? throw new InvalidOperationException("The configured Lidarr root folder no longer exists.");

        artist["qualityProfileId"] = configuration.LidarrQualityProfileId;
        artist["metadataProfileId"] = configuration.LidarrMetadataProfileId;
        artist["rootFolderPath"] = path;
        artist["monitored"] = true;
        artist["monitorNewItems"] = "none";
        artist.Remove("monitor");
        artist["addOptions"] = new JsonObject
        {
            ["searchForMissingAlbums"] = false,
            ["monitored"] = true,
            // Lidarr prioritizes an explicit album list over the broad monitor mode. `all` keeps
            // the artist itself monitored; the list restricts album monitoring to this request.
            ["monitor"] = "all",
            ["albumsToMonitor"] = new JsonArray(requestedForeignAlbumId)
        };
    }

    private async Task<JsonNode?> GetNodeAsync(string relativeRoute, CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, relativeRoute);
        using var response = await Client().SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonNode>(JsonOptions, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonNode?> GetNodeAsync(
        string relativeRoute,
        string baseUrl,
        string apiKey,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(HttpMethod.Get, relativeRoute, baseUrl, apiKey);
        using var response = await Client().SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonNode>(JsonOptions, cancellationToken).ConfigureAwait(false);
    }

    private async Task<JsonObject> SendObjectAsync(
        HttpMethod method,
        string relativeRoute,
        JsonObject body,
        CancellationToken cancellationToken)
    {
        using var request = CreateRequest(method, relativeRoute);
        request.Content = JsonContent.Create(body, options: JsonOptions);
        using var response = await Client().SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonObject>(JsonOptions, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Lidarr returned an empty response.");
    }

    private static string? Text(JsonNode? node, string property) =>
        node?[property]?.GetValue<string>();

    private static int? Integer(JsonNode? node, string property) =>
        node?[property]?.GetValue<int?>();

    private static double? Number(JsonNode? node, string property) =>
        node?[property]?.GetValue<double?>();

    private static bool? Boolean(JsonNode? node, string property) =>
        node?[property]?.GetValue<bool?>();

    private static IReadOnlyList<LidarrSetupOption> ProjectSetupOptions(JsonNode? node, string labelProperty)
    {
        if (node is not JsonArray array)
        {
            return Array.Empty<LidarrSetupOption>();
        }

        return array.OfType<JsonObject>()
            .Select(item => new LidarrSetupOption
            {
                Id = Integer(item, "id") ?? 0,
                Label = Text(item, labelProperty) ?? string.Empty
            })
            .Where(option => option.Id > 0 && !string.IsNullOrWhiteSpace(option.Label))
            .OrderBy(option => option.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private HttpClient Client()
    {
        var client = _httpClientFactory.CreateClient(ClientName);
        client.Timeout = TimeSpan.FromSeconds(30);
        return client;
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string relativeRoute)
    {
        var configuration = Configuration();
        return CreateRequest(method, relativeRoute, configuration.LidarrBaseUrl, configuration.LidarrApiKey);
    }

    private static HttpRequestMessage CreateRequest(
        HttpMethod method,
        string relativeRoute,
        string baseUrl,
        string apiKey)
    {
        if (!Uri.TryCreate(baseUrl?.Trim(), UriKind.Absolute, out var baseUri)
            || (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new InvalidOperationException("The Lidarr URL is invalid.");
        }

        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Any(char.IsControl))
        {
            throw new InvalidOperationException("The Lidarr API key is invalid.");
        }

        var normalized = new Uri(baseUri.AbsoluteUri.TrimEnd('/') + "/");
        var request = new HttpRequestMessage(method, new Uri(normalized, "api/v1/" + relativeRoute));
        request.Headers.Add("X-Api-Key", apiKey.Trim());
        return request;
    }

    private Configuration.PluginConfiguration Configuration()
    {
        var configuration = _configuration();
        if (!configuration.LidarrEnabled
            || string.IsNullOrWhiteSpace(configuration.LidarrApiKey)
            || configuration.LidarrRootFolderId <= 0
            || configuration.LidarrQualityProfileId <= 0
            || configuration.LidarrMetadataProfileId <= 0)
        {
            throw new InvalidOperationException("Lidarr is not fully configured in AureliaSync.");
        }

        return configuration;
    }

    private static Configuration.PluginConfiguration CurrentConfiguration() =>
        Plugin.Instance?.Configuration
        ?? throw new InvalidOperationException("AureliaSync is not initialized.");
}
