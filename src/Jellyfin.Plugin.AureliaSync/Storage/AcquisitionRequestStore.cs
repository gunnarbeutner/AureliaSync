using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.AureliaSync.Storage;

/// <summary>
/// Persists Lidarr requests independently from Lidarr's transient command queue.
/// </summary>
public sealed class AcquisitionRequestStore
{
    private const string SelectColumns =
        """
        SELECT request_id, user_id, idempotency_key, foreign_album_id, foreign_artist_id,
               title, artist_name, lidarr_artist_id, lidarr_album_id, lidarr_command_id,
               state, progress, jellyfin_item_id, error_message, created_at, updated_at
          FROM acquisition_requests
        """;

    private readonly SyncDatabase _database;

    /// <summary>Initializes a new instance of the <see cref="AcquisitionRequestStore"/> class.</summary>
    /// <param name="database">Plugin database.</param>
    public AcquisitionRequestStore(SyncDatabase database) => _database = database;

    /// <summary>Finds a retry of an existing request.</summary>
    /// <param name="userId">Owning user.</param>
    /// <param name="idempotencyKey">Retry key.</param>
    /// <returns>The existing request, or null.</returns>
    public AcquisitionRequestRecord? FindByIdempotencyKey(Guid userId, string idempotencyKey)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = SelectColumns + " WHERE user_id = $user AND idempotency_key = $key LIMIT 1;";
        command.Parameters.AddWithValue("$user", userId.ToString("N"));
        command.Parameters.AddWithValue("$key", idempotencyKey);
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    /// <summary>Finds a recent request for the same exact album.</summary>
    /// <param name="userId">Owning user.</param>
    /// <param name="foreignAlbumId">MusicBrainz release-group identifier.</param>
    /// <returns>The request, or null.</returns>
    public AcquisitionRequestRecord? FindByAlbum(Guid userId, string foreignAlbumId)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = SelectColumns
            + " WHERE user_id = $user AND foreign_album_id = $album ORDER BY updated_at DESC LIMIT 1;";
        command.Parameters.AddWithValue("$user", userId.ToString("N"));
        command.Parameters.AddWithValue("$album", foreignAlbumId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    /// <summary>Finds one request, constrained to its owner.</summary>
    /// <param name="userId">Owning user.</param>
    /// <param name="requestId">Request identifier.</param>
    /// <returns>The request, or null.</returns>
    public AcquisitionRequestRecord? Find(Guid userId, Guid requestId)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = SelectColumns + " WHERE user_id = $user AND request_id = $request LIMIT 1;";
        command.Parameters.AddWithValue("$user", userId.ToString("N"));
        command.Parameters.AddWithValue("$request", requestId.ToString("N"));
        using var reader = command.ExecuteReader();
        return reader.Read() ? Read(reader) : null;
    }

    /// <summary>Lists requests visible to one user.</summary>
    /// <param name="userId">Owning user.</param>
    /// <returns>Newest requests first.</returns>
    public IReadOnlyList<AcquisitionRequestRecord> List(Guid userId)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText = SelectColumns + " WHERE user_id = $user ORDER BY updated_at DESC;";
        command.Parameters.AddWithValue("$user", userId.ToString("N"));
        using var reader = command.ExecuteReader();
        var results = new List<AcquisitionRequestRecord>();
        while (reader.Read())
        {
            results.Add(Read(reader));
        }

        return results;
    }

    /// <summary>Counts requests created by a user since a point in time.</summary>
    /// <param name="userId">Owning user.</param>
    /// <param name="since">Inclusive lower bound.</param>
    /// <returns>Request count.</returns>
    public long CountSince(Guid userId, DateTimeOffset since)
    {
        using var connection = _database.Open();
        using var command = connection.CreateCommand();
        command.CommandText =
            "SELECT COUNT(*) FROM acquisition_requests "
            + "WHERE user_id = $user AND created_at >= $since AND state <> 'failed';";
        command.Parameters.AddWithValue("$user", userId.ToString("N"));
        command.Parameters.AddWithValue("$since", since.ToUnixTimeMilliseconds());
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    /// <summary>Creates a request.</summary>
    /// <param name="record">Request to persist.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes after commit.</returns>
    public Task CreateAsync(AcquisitionRequestRecord record, CancellationToken cancellationToken = default) =>
        _database.WriteAsync(
            (connection, transaction) =>
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText =
                    """
                    INSERT INTO acquisition_requests (
                        request_id, user_id, idempotency_key, foreign_album_id, foreign_artist_id,
                        title, artist_name, lidarr_artist_id, lidarr_album_id, lidarr_command_id,
                        state, progress, jellyfin_item_id, error_message, created_at, updated_at)
                    VALUES ($request, $user, $key, $album, $artist, $title, $artistName,
                            $lidarrArtist, $lidarrAlbum, $command, $state, $progress, $jellyfin,
                            $error, $created, $updated);
                    """;
                Bind(command, record);
                command.ExecuteNonQuery();
            },
            cancellationToken);

    /// <summary>Updates mutable request state.</summary>
    /// <param name="record">Request to update.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes after commit.</returns>
    public Task UpdateAsync(AcquisitionRequestRecord record, CancellationToken cancellationToken = default) =>
        _database.WriteAsync(
            (connection, transaction) =>
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText =
                    """
                    UPDATE acquisition_requests
                       SET foreign_artist_id = $artist, title = $title, artist_name = $artistName,
                           lidarr_artist_id = $lidarrArtist, lidarr_album_id = $lidarrAlbum,
                           lidarr_command_id = $command, state = $state, progress = $progress,
                           jellyfin_item_id = $jellyfin, error_message = $error, updated_at = $updated
                     WHERE request_id = $request;
                    """;
                Bind(command, record);
                command.ExecuteNonQuery();
            },
            cancellationToken);

    private static void Bind(SqliteCommand command, AcquisitionRequestRecord record)
    {
        command.Parameters.AddWithValue("$request", record.RequestId.ToString("N"));
        command.Parameters.AddWithValue("$user", record.UserId.ToString("N"));
        command.Parameters.AddWithValue("$key", record.IdempotencyKey);
        command.Parameters.AddWithValue("$album", record.ForeignAlbumId);
        command.Parameters.AddWithValue("$artist", (object?)record.ForeignArtistId ?? DBNull.Value);
        command.Parameters.AddWithValue("$title", record.Title);
        command.Parameters.AddWithValue("$artistName", record.ArtistName);
        command.Parameters.AddWithValue("$lidarrArtist", (object?)record.LidarrArtistId ?? DBNull.Value);
        command.Parameters.AddWithValue("$lidarrAlbum", (object?)record.LidarrAlbumId ?? DBNull.Value);
        command.Parameters.AddWithValue("$command", (object?)record.LidarrCommandId ?? DBNull.Value);
        command.Parameters.AddWithValue("$state", record.State);
        command.Parameters.AddWithValue("$progress", (object?)record.Progress ?? DBNull.Value);
        command.Parameters.AddWithValue("$jellyfin", (object?)record.JellyfinItemId ?? DBNull.Value);
        command.Parameters.AddWithValue("$error", (object?)record.ErrorMessage ?? DBNull.Value);
        command.Parameters.AddWithValue("$created", record.CreatedAt.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$updated", record.UpdatedAt.ToUnixTimeMilliseconds());
    }

    private static AcquisitionRequestRecord Read(SqliteDataReader reader) =>
        new AcquisitionRequestRecord
        {
            RequestId = Guid.ParseExact(reader.GetString(0), "N"),
            UserId = Guid.ParseExact(reader.GetString(1), "N"),
            IdempotencyKey = reader.GetString(2),
            ForeignAlbumId = reader.GetString(3),
            ForeignArtistId = reader.IsDBNull(4) ? null : reader.GetString(4),
            Title = reader.GetString(5),
            ArtistName = reader.GetString(6),
            LidarrArtistId = reader.IsDBNull(7) ? null : reader.GetInt32(7),
            LidarrAlbumId = reader.IsDBNull(8) ? null : reader.GetInt32(8),
            LidarrCommandId = reader.IsDBNull(9) ? null : reader.GetInt32(9),
            State = reader.GetString(10),
            Progress = reader.IsDBNull(11) ? null : reader.GetDouble(11),
            JellyfinItemId = reader.IsDBNull(12) ? null : reader.GetString(12),
            ErrorMessage = reader.IsDBNull(13) ? null : reader.GetString(13),
            CreatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(14)),
            UpdatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(15))
        };
}
