# MultiFunPlayer Server

For the current end-to-end source run, test, Docker, and fnOS procedures, see
[`Docs/docs/migration/current-usage-testing-deployment.md`](../../Docs/docs/migration/current-usage-testing-deployment.md).

The server is the Linux/fnOS host boundary for the portable `Core` and
`Application` assemblies. It owns HTTP, WebSocket, scheduling, storage and
authentication; it does not reference WPF, Stylet, registry, or Windows device
APIs.

Build the SPA first for a local combined host:

    ./build.sh run server

The root script resolves user-local .NET/Node installations, restores locked
dependencies when needed, builds the SPA, creates `.local/mfp` persistent
roots, and starts the Release server on loopback. Use `./build.sh help` for Web
Demo, tests, Docker, server archive, and fnOS package modes. The server copies
Source/MultiFunPlayer.Web/dist into its output and serves
the SPA with a fallback route. Without a built dist directory it serves the
small static preview instead.

Run from the repository root with `./build.sh run server`.
Set `MFP_SCRIPTS_PATH` (or `MFP_SCRIPTS_ROOT`) to a directory containing
`.funscript` files. If
`MFP_AUTH_TOKEN` is non-empty, all API and WebSocket requests require either
`Authorization: Bearer <token>` or `X-MFP-Token: <token>`; health endpoints stay
anonymous. The token is never included in logs or response bodies.

The fnOS FPK keeps the managed `/scripts` root and mounts the first
system-authorized folder read-only at `/scripts/external`. The Scripts page uses
the official fnOS shared-access picker to add the mapping and opens fnOS App
Settings to remove it. Removing a mapping never deletes the source folder or its
files. Authorization changes require an app restart before Docker recreates the
bind mount. The settings response reports
configured, active, unavailable, and restart-required states without exposing
the NAS host path.
Set `MFP_KEYS_PATH` (or `MFP_KEYS_ROOT`) to enable persistent ASP.NET Data
Protection keys in a mounted volume; without it, local development uses the
framework's ephemeral key repository. Persistent keys use ASP.NET Core's
automatic key rotation with a 90-day default lifetime. Set
`MFP_DATA_PROTECTION_KEY_LIFETIME_DAYS` (or
`MultiFunPlayer:DataProtectionKeyLifetimeDays`) between 7 and 3650 days to
adjust future key generation. Keep older key files in the mounted `/keys` root
for decryption of existing protected data; do not delete them as part of
rotation.

For first-run pairing, set `MFP_PAIRING_TOKEN` and leave `MFP_AUTH_TOKEN` unset.
POST a JSON body containing `pairingToken` and a new `authToken` (at least 16
characters) to `/api/v1/auth/pair`. The server stores only a SHA-256 hash under
`/config/auth-token.json`; pairing is rejected after the first successful run.

`/hubs/state` is a text WebSocket stream of the same status shape returned by
`/api/v1/status`. Each subscriber has a one-item latest-value queue, so a slow
browser cannot retain unbounded snapshots or stop the player.

The contract is available at `/openapi/v1.json`. Browser WebSocket clients use
the `mfp-auth.<base64url-token>` subprotocol because browser APIs cannot attach
a custom header. The token is not placed in the WebSocket URL, avoiding the
usual request-URL access-log leak.

`GET /api/v1/logs?limit=100` returns structured runtime diagnostics. The
in-memory ring is bounded by `MultiFunPlayer:LogCapacity` (default 500); once
full, oldest entries are discarded and the response marks `truncated: true`.
Message fields and structured properties matching token, secret, password,
authorization, cookie, API key, or credential names are replaced with
`[REDACTED]` before retention. The same sanitized entries are appended as
bounded JSONL under the configured logs root and can be downloaded from
`GET /api/v1/logs/file`; once the file reaches 4 MiB it is rotated to
`runtime.log.1`.

`GET /api/v1/settings` exposes only non-secret effective server settings. The
serial device view is available at `GET /api/v1/devices/serial`; it enumerates
stable `/dev/serial/by-id` links (or `MFP_SERIAL_BY_ID_ROOT`) and never opens a
device. Serial output uses the separate bounded `SerialOutputTransport` and
requires an explicit device mapping and permissions in a container.

To import an existing desktop JSON once, set `MFP_LEGACY_CONFIG_PATH` to an
explicitly mounted file before starting the server. The server reads at most
4 MiB, omits secret-like fields and endpoints with user information, queries,
or fragments, writes `migrated-configuration.json` under the config volume,
and never modifies the source. The file is a report, not an active playback,
calibration, or device configuration. Re-enter required values in the Web UI.
If the report already exists it is left untouched. A report created by an older
build may retain credentials embedded in a URL; do not share it. If affected,
restrict access, rotate the exposed credentials as appropriate, and remove or
securely quarantine the old report before regenerating it from the original.
`GET /api/v1/configuration/migration` reports `disabled`, `source-not-found`,
`migrated`, `already-present`, or `failed`.

`GET /api/v1/adapters` is a versioned, read-only capability inventory. It
lists portable direct transport contracts (`tcp`, `udp`, `websocket`,
`ofs-websocket`, `serial`, and `file`) separately from adapter implementation status. Entries marked
`planned` or `contract-only` describe migration boundaries, not active
connections. Windows-player integrations are marked `external-proxy` or
`unsupported` with required services; this endpoint does not create pretend
media/output CRUD resources.

`POST /api/v1/runtime/routes/{sourceId}/navigate` seeks within the named script
bound to the selected source. The action is one of `bookmark-name`,
`bookmark-index`, `bookmark-next`, `bookmark-previous`, `chapter-name`,
`chapter-index`, `chapter-next`, `chapter-previous`, or `script-start`.
Provide `name` only to a name action and a zero-based `index` only to an index
action. Script start optionally accepts `offsetSeconds` and `onlyWhenBefore`.
For example: `{ "action": "bookmark-name", "name": "Intro" }`. The response
returns the selected `scriptId` and seek `positionSeconds`. No destination is
HTTP 404; no named binding or usable media clock is HTTP 409. Invalid selectors
are HTTP 400. Internal sources share one media clock and must have it loaded;
external sources must expose a fresh timeline and accept seek. This is not an
API for editing or running bounded loop segments.

`GET`, `PUT`, and `DELETE /api/v1/runtime/routes/{sourceId}/segment-loop`
read, set, or clear a bounded loop. `PUT` accepts
`{ "startSeconds": 0.4, "endSeconds": 0.55 }` or `{ "currentChapter": true }`;
the latter requires a named bound script. It seeks to the start immediately
without starting playback. The response contains `active`, both endpoints and
`ownerSourceId` when active. All Internal routes use a single clock, so another
Internal route may read the segment but cannot replace or clear its owner's
segment. A segment temporarily takes priority over whole-media looping; pause
preserves it, while stop, loading another clip, replacing the bound script or
removing the owner clears it. An explicit seek at least one second beyond its
range also clears it. While the bounded wrap is pending, new routed and global
frames outside the interval are not submitted. The endpoint rejects activation
when a connected Internal target uses keyframe polling. It does not recall bytes
already delivered to a receiver or claim physical output isolation. The
`runtime.segment-loop.internal` capability is independent of external clocks.

`runtime.segment-loop.observed-http` supports Emby and Jellyfin with a named
script, fresh media observations and a connected fixed output. For these routes
`PUT` arms the loop and dispatches a seek; it does **not** claim the player moved.
`GET` reports `phase`: `dispatching`, `awaiting-observation`, `running`,
`faulted`, or `retired`. TCP output is withheld until the same connection and
media report in-range progress via a poll started after the seek was accepted.
An HTTP success or an older poll that completes late does not reopen output.
A new explicit API or script-navigation seek is also held until independently
observed. A target strictly within the one-second margins retains the segment;
a target at or beyond a margin clears it only after the remote sample confirms
it crossed that margin. A failed seek, confirmation timeout or unexplained seek
revision faults the binding instead of retrying; changing media or reconnecting
retires it. Clear or set a new segment if it faults. This observes player state,
not a remote command ID or hardware action. The Web Runtime cards expose these
controls for supported sources; other external adapters do not expose bounded loops.

`POST /api/v1/scripts` accepts `{ "id": "name.funscript", "content": "..." }`
and writes only valid JSON below the configured scripts root. Uploads are
limited to 8 MiB, reject path traversal and symbolic links, and do not
overwrite an existing file unless `overwrite: true` is supplied.

Output targets are managed through `/api/v1/output-targets` and the
`connect`, `disconnect`, update, and delete subroutes. The direct registry
supports `tcp`, `udp`, `websocket`, `file`, `serial`, and `the-handy`; definitions
are stored as non-secret JSON below the config root. File endpoints are relative
to the logs root, while serial endpoints must use a stable Linux device path
or a COM name. The Handy endpoints use the existing Handy HTTP API v2 and
accept a `sourceAxis` (default `L0`) and `updateRateHz` from 1 to 333 (default
100, matching the desktop 10 ms fixed output). The server samples engine frames per target at that rate; it tolerates up
to 10% scheduler jitter at the sample boundary so normal timer variance is not
counted as a drop. Seeking backwards resets the sampler so a seek is delivered
immediately. Set
`MFP_THE_HANDY_CONNECTION_KEY` in the
host environment; the key is sent as `X-Connection-Key` and is never persisted
or returned by the API. Connection failures remain visible as `lastError` and
do not terminate the host. A The Handy endpoint may point to a local HTTP
simulator for integration testing, but production devices should use the
official HTTPS API endpoint.

`GET /api/v1/output-targets` also returns bounded diagnostics for each target:
`sentFrames`, `coalescedFrames`, `droppedFrames`, `failedFrames`, `reconnects`,
and `lastSentAtUtc`, plus the latest `lastError` from a failed sink write.
`coalescedFrames` is the canonical name for the per-target rate-limiter's
coalesced sample count. `droppedFrames` remains a historical response alias
for older clients and is not a transport-loss count; `failedFrames` records
sink write failures. A sent frame means the sink accepted it; TCode transports
use a bounded target-owned worker so physical writes complete asynchronously
without blocking other output targets. Counters accumulate for the current
server process across disconnect/reconnect and reset on restart. A successful
later write clears the transient `lastError`; reconnect remains an
explicit lifecycle operation.

Device-axis behavior is managed as one fixed TCode 0.3 configuration containing
`L0`, `L1`, `L2`, `R0`, `R1`, `R2`, `V0`, `V1`, `A0`, `A1`, and `A2`.
`GET /api/v1/device-axes` always returns all 11 effective settings. Replace the
complete configuration atomically with `PUT /api/v1/device-axes` and a body of
`{ "axes": [...] }`; incomplete, duplicate, or unknown axes are rejected before
anything is applied. The full set is persisted once in
`device-axis-settings.json` below the config root. The legacy per-axis `PUT`
route remains available for compatibility, while per-axis `DELETE` resets that
axis to its default policy instead of removing it from the fixed set. Each axis
may also persist an optional positive `maximumTravel` calibration value. The Web
UI interprets this as millimeters for `L` axes, degrees for `R` axes, and percent
for `V/A` axes. It is visualization metadata and does not change normalized
TCode output or bypass the configured range and limit policy.

Media sources are managed through `/api/v1/media-sources` and the matching
`connect`, `disconnect`, update, and delete subroutes. Connected network-native
sources additionally expose `POST /api/v1/media-sources/{id}/play`,
`POST /api/v1/media-sources/{id}/pause`, and
`POST /api/v1/media-sources/{id}/seek` with a JSON body such as
`{ "positionSeconds": 12.5 }`. These commands are serialized by the registry,
remain backend-owned, and return `502` when the configured adapter cannot
execute them. The `internal` source
is directly available to the headless timeline. OFS is a direct WebSocket
adapter implementing the event/command envelope observed in the desktop
client: `media_change`, `play_change`, `duration_change`, `time_change`,
`playbackspeed_change`, `funscript_change`, `funscript_remove`, and
`project_change`, with `change_play`, `change_time`, and
`change_playbackspeed` commands. OFS has no capability handshake in that
protocol, so the server reports only a successful WebSocket upgrade and does
not claim unobserved features.

Emby and Jellyfin use the real `/System/Ping` plus `/Sessions` JSON contract;
the adapter polls `PlayState`/`NowPlayingItem` and sends `Pause`, `Unpause`,
and `Seek` commands. Plex uses `/player/timeline/poll` and the timeline
metadata key to read the XML `Part` path/duration, then sends the documented
playback commands. A source is marked connected only after the session or
timeline response parses successfully; a server health response alone never
claims a media clock. `GET /api/v1/media-sources` includes the latest
normalized `mediaState` when available. Set `secretRef` to an environment
variable name, or use the defaults `MFP_EMBY_API_KEY`,
`MFP_JELLYFIN_API_KEY`, and `MFP_PLEX_TOKEN`; secret values are never stored
in `media-sources.json` or returned by the API. `deviceId` selects an Emby or
Jellyfin session and is used as the Plex target-client identifier. The Web UI
exposes both fields; it returns the non-secret `deviceId` for editing but never
returns `secretRef`. When an update omits `secretRef`, the existing reference
is retained so editing a name or endpoint cannot silently clear credentials.

VLC uses the documented `/requests/status.json` and `/requests/playlist.json`
HTTP endpoints and accepts the optional `MFP_VLC_PASSWORD` secret for Basic
authentication. MPC-HC/BE uses `/variables.html` plus `command.html` HTTP
commands and does not require a secret. Both adapters expose a normalized
media clock and play/pause/seek controls; the player web interfaces must be
bound to a reachable address and protected by the deployment network. MPV,
Whirligig, DeoVR, and HereSphere remain `blocked` external-proxy capabilities
until a documented remote adapter or companion process is provided. Source
endpoints accept only `http(s)` for network media and `ws(s)` for OFS, never
accept embedded credentials, and expose connection failures instead of
pretending to be connected.
