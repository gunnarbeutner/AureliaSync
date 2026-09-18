using Microsoft.Data.Sqlite;

namespace Jellyfin.Plugin.AureliaSync.Storage.Migrations;

/// <summary>
/// Repairs development databases that reached schema version seven before the acquisition table
/// was included in that migration. Fresh databases already have the table and this is a no-op.
/// </summary>
public sealed class M008RepairAcquisitionRequests : IMigration
{
    /// <inheritdoc />
    public int Version => 8;

    /// <inheritdoc />
    public string Name => "repair-acquisition-requests";

    /// <inheritdoc />
    public void Apply(SqliteConnection connection, SqliteTransaction transaction)
    {
        SyncDatabase.Execute(
            connection,
            """
            CREATE TABLE IF NOT EXISTS acquisition_requests (
                request_id TEXT PRIMARY KEY,
                user_id TEXT NOT NULL,
                idempotency_key TEXT NOT NULL,
                foreign_album_id TEXT NOT NULL,
                foreign_artist_id TEXT,
                title TEXT NOT NULL,
                artist_name TEXT NOT NULL,
                lidarr_artist_id INTEGER,
                lidarr_album_id INTEGER,
                lidarr_command_id INTEGER,
                state TEXT NOT NULL,
                progress REAL,
                jellyfin_item_id TEXT,
                error_message TEXT,
                created_at INTEGER NOT NULL,
                updated_at INTEGER NOT NULL,
                UNIQUE(user_id, idempotency_key)
            );

            CREATE INDEX IF NOT EXISTS ix_acquisition_requests_user_updated
                ON acquisition_requests(user_id, updated_at DESC);
            CREATE INDEX IF NOT EXISTS ix_acquisition_requests_album
                ON acquisition_requests(foreign_album_id, updated_at DESC);
            CREATE INDEX IF NOT EXISTS ix_acquisition_requests_state
                ON acquisition_requests(state, updated_at);
            """,
            transaction);
    }
}
