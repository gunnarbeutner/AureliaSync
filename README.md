# AureliaSync

A Jellyfin server plugin that gives the [Aurelia](https://github.com/gunnarbeutner/Aurelia) music
client a resumable, ordered, idempotent library synchronisation protocol and an optional,
permission-gated Lidarr music-request gateway.

It replaces Aurelia's repeated offset-based crawls over artists, albums, tracks, playlists, genres
and playlist contents with a durable change journal and per-client checkpoints. Current Aurelia clients require this plugin for catalog synchronization; there is no stock-API fallback.

The full design specification lives in [`PLAN.md`](PLAN.md).

| | |
|---|---|
| **Plugin GUID** | `3fbf911d-ab0c-46dc-81d6-b3317bb8b176` |
| **Repository manifest** | `https://gunnarbeutner.github.io/AureliaSync/manifest.json` |
| **Supported server** | 1.x: Jellyfin 10.11.x/net9.0; 2.x: Jellyfin 12.1+/net10.0 |
| **Licence** | GPL-3.0-only |

## The plugin is read-only with respect to Jellyfin

This is the property that makes installing and rolling back safe, so it is stated up front and
enforced by review: **AureliaSync never writes to Jellyfin's database and never calls a mutating
Jellyfin API.**

The complete set of Jellyfin calls it makes is:

- `ILibraryManager.GetItemIds` / `GetItemList` / `GetArtists` / `GetAlbumArtists` / `GetMusicGenres` / `GetMusicGenreId`
- `IUserManager.GetUserById`
- `IImageProcessor.GetImageCacheTag`
- read-only subscriptions to `ILibraryManager.ItemAdded/ItemUpdated/ItemRemoved` and
  `IUserDataManager.UserDataSaved` (from Phase 3 onward)

All plugin state lives in its own SQLite database under the Jellyfin **data** directory
(`<DataPath>/aureliasync/aureliasync.db`) — deliberately *not* under `plugins/`, so it survives
plugin upgrades and is never touched by Jellyfin's plugin-directory cleanup.

Uninstalling the plugin leaves the server exactly as it was found. The database file is left on disk
so that reinstalling resumes existing client checkpoints rather than forcing a fresh snapshot.

When the optional Lidarr integration is enabled, the plugin can add and monitor albums in **Lidarr**.
That does not change Jellyfin directly: Lidarr imports into the administrator-selected music folder,
and Jellyfin discovers the files through its normal library scan. The Lidarr API key stays on the
server and is never included in an Aurelia response or log message.

## Version lanes

Jellyfin selects a plugin release with
`versions.Where(targetAbi <= appVersion).OrderByDescending(VersionNumber).First()` — the **highest
version number** among ABI-compatible entries wins. A newer server would therefore select an older,
incompatible build and fail to load it. Releases are consequently partitioned into lanes:

| Lane | Major versions | `targetAbi` | TFM | Jellyfin |
|---|---|---|---|---|
| Current | `0.x`, `1.x` | `10.11.0.0` | net9.0 | 10.11.x |
| Current 12.x | `2.x` | `12.1.0.0` | net10.0 | 12.1 and later |

**Every version in a lower lane must sort below every version in a higher one.** The release
workflow refuses a tag whose major version does not belong to the lane being built.

## HTTP API

All endpoints live under `/AureliaSync/v1` and require normal Jellyfin authentication (the standard
`Authorization: MediaBrowser Token="…"` header). Endpoints marked administrative additionally
require the `RequiresElevation` policy.

User identity is derived **exclusively** from the authenticated principal. A request body may never
select a user scope, and API-key authentication is rejected because it carries no user scope.

| Method | Path | Purpose |
|---|---|---|
| `GET` | `/status` | Capability probe: versions, health, journal head/floor, whether this user needs a snapshot. Cheap — runs no library queries |
| `POST` | `/sessions` | Open or resume a delivery session |
| `GET` | `/sessions/{id}` | Materialisation and delivery progress |
| `GET` | `/sessions/{id}/stream` | Bounded NDJSON segment after an opaque cursor |
| `POST` | `/sessions/{id}/ack` | Advance the durable per-client checkpoint |
| `DELETE` | `/sessions/{id}` | Release session state, preserving the checkpoint |
| `POST` | `/subscription/reset` | Abandon the checkpoint and request a fresh snapshot |
| `GET` | `/admin/diagnostics` | Administrator observability *(admin only)* |
| `GET` | `/lidarr/status` | Lidarr capability, health, and the calling user's request permission |
| `GET` | `/lidarr/search?query=…` | Projected album lookup; no generic Lidarr proxy |
| `GET` | `/lidarr/artists/{musicBrainzId}/albums` | Exact artist discography for Aurelia's missing-albums shelf |
| `POST` | `/lidarr/requests` | Idempotently request one MusicBrainz release group |
| `GET` | `/lidarr/requests` | Reconcile and list the calling user's request lifecycle |
| `GET` | `/lidarr/requests/{id}` | Read one request owned by the calling user |

### Configuring Lidarr

In Jellyfin Dashboard → Plugins → Aurelia Sync, enable Lidarr and set:

- the internal Lidarr URL and API key;
- one root-folder ID, quality-profile ID, and metadata-profile ID controlled by the administrator;
- either “allow every authenticated user” or a comma-separated Jellyfin user-ID allowlist;
- the per-user daily request limit.

Administrators are always permitted. The numeric IDs are available from Lidarr's v1 API endpoints
`/api/v1/rootfolder`, `/api/v1/qualityprofile`, and `/api/v1/metadataprofile` using Lidarr's
`X-Api-Key` header. Aurelia users cannot override those selections, submit filesystem paths, delete
media, manage indexers, or invoke arbitrary commands.

Request states are `requested`, `searching`, `queued`, `downloading`, `waitingForJellyfin`,
`available`, and `failed`. `waitingForJellyfin` means Lidarr has imported files but the exact
MusicBrainz release-group ID has not appeared in the caller's visible Jellyfin library yet.

### Streaming contract

A segment is a bounded NDJSON response. The first line is `segment.begin`, the last is `segment.end`,
and every line between them is one record envelope.

> **A segment is valid only if it ends with a `segment.end` line.**
>
> If the stream ends without one, or contains a line of kind `error`, the client must discard the
> **entire** segment and retry from its last acknowledged cursor. Nothing in a discarded segment may
> be applied.

This rule is what makes replay safe: a client never commits a partially received segment, and the
server is free to terminate a response at any point (record limit, byte limit, time budget, or
failure) without coordinating with the client.

Acknowledgement is cumulative and idempotent. Repeating an acknowledgement returns the stored result
with no side effects; a lower cursor is an accepted no-op; a cursor that was never issued to the
session is rejected. Clients acknowledge only what they have durably committed locally — never data
merely received into memory.

## Building

Requires the .NET 10 SDK. Install the .NET 9 and .NET 10 runtimes to execute both test targets.

```bash
dotnet build AureliaSync.sln -c Release -warnaserror
dotnet test tests/Jellyfin.Plugin.AureliaSync.Tests
```

The plugin must ship **only** its own assembly. Jellyfin's own libraries and `Microsoft.Data.Sqlite`
are referenced with `ExcludeAssets=runtime` and resolved at runtime from the server, because loading
a second copy of `SQLitePCLRaw` into the plugin's `AssemblyLoadContext` would duplicate a
process-global native provider registration. CI fails the build if any framework assembly appears in
the output.

## Installing

1. Jellyfin Dashboard → Plugins → Repositories → Add
   `https://gunnarbeutner.github.io/AureliaSync/manifest.json`
2. Catalog → **Aurelia Sync** → Install
3. Restart Jellyfin — plugin API routes are registered at startup, so they do not exist until then.

To roll back: Dashboard → Plugins → Aurelia Sync → Uninstall → restart. The database file is left in
place; delete `<DataPath>/aureliasync/` by hand if you want a clean slate.

## Jellyfin 12.1 deployment

The stable 12.x lane uses Jellyfin 12.1.0 and Microsoft.Data.Sqlite 10.0.11,
matching the host. Both API targets have automated tests. Release tags select
one package lane (0/1 -> net9.0; 2 -> net10.0); package metadata and the
runtime status endpoint report the same ABI.

Preserve `data/aureliasync` when upgrading. A server migration can alter
entities without raising plugin events: invalidate reconciliation watermarks
and observed revisions during the stopped cutover, then run full
reconciliation after Jellyfin's required library scan. Do not erase client
checkpoints as a routine upgrade step.

Playlist snapshots retain the existing first-occurrence-only view. Jellyfin
12.1's stock endpoint still identifies playlist entries by item ID; the
protocol does not promise independent duplicate-occurrence editing.
