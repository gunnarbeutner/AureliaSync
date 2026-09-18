using System;
using System.IO;
using System.Threading.Tasks;
using Jellyfin.Plugin.AureliaSync.Storage;
using Jellyfin.Plugin.AureliaSync.Storage.Migrations;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.AureliaSync.Tests;

public sealed class AcquisitionRequestStoreTests : IDisposable
{
    private readonly string _directory;
    private readonly SyncDatabase _database;
    private readonly AcquisitionRequestStore _store;

    public AcquisitionRequestStoreTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "aureliasync-requests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, "requests.db");
        new MigrationRunner(NullLogger.Instance).Run(path);
        _database = new SyncDatabase(path, NullLogger<SyncDatabase>.Instance);
        _store = new AcquisitionRequestStore(_database);
    }

    public void Dispose()
    {
        _database.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // A leaked test directory must not fail the suite.
        }
    }

    [Fact]
    public async Task RequestRoundTripsAndUpdatesWithoutLosingIdempotency()
    {
        var user = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var request = new AcquisitionRequestRecord
        {
            RequestId = Guid.NewGuid(),
            UserId = user,
            IdempotencyKey = "retry-key-123",
            ForeignAlbumId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
            ForeignArtistId = "11111111-2222-3333-4444-555555555555",
            Title = "Record",
            ArtistName = "Artist",
            State = "requested",
            CreatedAt = now,
            UpdatedAt = now
        };

        await _store.CreateAsync(request);
        var saved = _store.FindByIdempotencyKey(user, request.IdempotencyKey);
        Assert.NotNull(saved);
        Assert.Equal(request.ForeignAlbumId, saved.ForeignAlbumId);

        request.State = "downloading";
        request.Progress = 0.5;
        request.LidarrAlbumId = 42;
        request.UpdatedAt = now.AddMinutes(1);
        await _store.UpdateAsync(request);

        var updated = Assert.Single(_store.List(user));
        Assert.Equal("downloading", updated.State);
        Assert.Equal(0.5, updated.Progress);
        Assert.Equal(42, updated.LidarrAlbumId);
        Assert.Equal(1, _store.CountSince(user, now.AddMinutes(-1)));

        await _store.CreateAsync(new AcquisitionRequestRecord
        {
            RequestId = Guid.NewGuid(),
            UserId = user,
            IdempotencyKey = "failed-retry-key",
            ForeignAlbumId = "ffffffff-bbbb-cccc-dddd-eeeeeeeeeeee",
            Title = "Failed Record",
            ArtistName = "Artist",
            State = "failed",
            CreatedAt = now,
            UpdatedAt = now
        });

        Assert.Equal(1, _store.CountSince(user, now.AddMinutes(-1)));
    }
}
