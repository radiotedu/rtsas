# Architecture

## Process view

```text
┌──────────────────────────── RTSAS-Rattle.exe ────────────────────────────┐
│ .NET 10 WinForms host                                                    │
│   MainForm / pages / dialogs      AppServices (lifecycle, status cache)   │
│   AudioStreamServer ── MountPointStream ── BoundedByteQueue ── writers   │
│   StreamMonitorService (HTTP/Icy probes)   RemoteApiServer (TCP HTTP)     │
│   ConfigStorageService / AuditLogService / StreamHistoryService          │
│   MockStreamServer (optional demo, 127.0.0.1:8000)                        │
│                          │ Wasmtime 51.0.2, in-process                    │
│                  RattleCore (single worker thread)                        │
│                  rtsas-rattle-core.wasm  ← compiled from main.rt          │
└──────────────────────────────────────────────────────────────────────────┘
```

There is no JavaScript runtime, browser, Node process or external service in the app. The Rattle WebAssembly is embedded as a managed resource in the executable.

## Rattle boundary

Rattle owns deterministic, side-effect-free decisions. The host passes one tab-separated request line and receives `ok\t<payload>` or `error\t<message>`. Arbitrary text is encoded as lowercase hex UTF-8 on the wire. The Rattle module gets input through `sys.read`, writes output through `sys.write`, diagnostics through `sys.report`, and uses `rattle.abort`, `rattle.trap`, `rattle.remainder`.

Policy commands (see [RATTLE_CORE.md](RATTLE_CORE.md) for fields):

`health`, `normalize-mount`, `mount-alias`, `content-profile`, `format-from-mime`, `audio-info`, `bitrate-parse`, `icy-frame`, `listener-admission`, `ip-location`, `rbac`, `role-mask`, `channel-validate`, `probe-plan`, `format-duration`, `icecast-source-match`, `csv-field-hex`, `sanitize-header-hex`, `tinyice-name`.

The host calls a Rattle decision for policy and keeps its managed reference implementation for parity tests and fallback. If the WASM host throws a transport error or times out, the core is retired, the managed reference takes over, the About page shows the fallback state, and the fallback count/errors are recorded.

### Concurrency

`RattleCore.Invoke` uses two locks:

- `_sync` protects the input byte queue, output line queue and completion state, and is used with `Monitor.Wait` to wait for a response.
- `_requestLock` is held for the **entire** request/response exchange. This is essential because `Monitor.Wait` releases `_sync`; without a separate gate, a second thread could enqueue another request and consume the first thread’s response. The earlier bug produced a `probe-plan` response of `"1"` (an `icecast-source-match` result) under concurrent monitoring. The lock is verified by repeated concurrent probe tests.

The Rattle worker is single-threaded. Calls are serialized at the request gate; the worker consumes one line, produces one response line, and waits for the next request.

## Host services

- **`AppServices`** — owns settings, the status cache, the monitor, the embedded server, the remote API, the demo server, audit and history. It serializes refresh work with `_refreshGate`, exposes snapshots instead of mutable collections, and marshals UI updates with `SafeUi` to the WinForms synchronization context.
- **`StreamMonitorService`** — chooses a probe plan from the Rattle `probe-plan` command, then runs Icecast JSON/admin XML, SHOUTcast v2/v1, or direct ICY probes. It parses results into `StreamStatus` and uses Rattle for source matching, format/bitrate/audio-info parsing and duration formatting. Per-probe cancellation and a per-attempt budget keep one bad target from stalling the rest.
- **`AudioStreamServer` / `MountPointStream`** — TCP listener for source and client connections. Each mount tracks source sessions and connected listeners. Source ingest validates authentication and headers, creates a source generation, publishes audio chunks and stats, and never waits on a listener socket. Each listener has an async writer task and a bounded queue; overflow disconnects that listener only. Source replacement cancels the old session; an old close only affects its own generation.
- **`RemoteApiServer` / `RemoteApiClient`** — a small HTTP/1.1 server implemented over `TcpListener`, with request-size/time limits, token sessions, role masks, login rate limiting and JSON responses. `RemoteApiClient` uses it for the Remote Console forms. It does not use `HttpListener`, so no Windows URL ACL is required.
- **`ConfigStorageService`** — stores settings in `config.json` under the app data directory. Saves are atomic (write temp then replace). Channel IDs are preserved across saves so status/history keep their identity. Secrets are DPAPI-encrypted on disk; password hashes are PBKDF2-SHA256 with a per-password salt. Legacy RTSAS configuration is only read for import.
- **`AuditLogService` / `StreamHistoryService`** — append-only-style JSON audit records and 24-hour history snapshots; history is pruned and saved.
- **`MockStreamServer`** — optional loopback-only demo Icecast/SHOUTcast endpoint with status JSON/XML, listener XML, v1/v2 stats and tiny stream responses. Requests are handled sequentially, which keeps the demo deterministic under concurrent probes.

## UI

The shell is a `MainForm` with a sidebar, a two-column header (title/subtitle + service pills) and a page host. Pages are `UserControl`s with their own `RefreshFromServices` methods; `AppServices` events trigger refreshes through `SafeUi`. Custom `RoundedPanel`, `RoundedButton`, `StatusPill`, `MetricCard`, `NavButton` and chart controls paint with GDI+ to keep a consistent dark/light theme.

The app is built with `ApplicationHighDpiMode=DpiUnaware`. All layout constants are in logical pixels; this avoids clipping that would otherwise occur when fonts scale faster than fixed control sizes on 125–150% displays. The tradeoff is a slightly soft rendering on high-DPI monitors.

## Persistence and data flow

1. User edits settings or channels → `AppServices` validates with Rattle, updates the in-memory settings under `_syncRoot`, saves atomically, then applies runtime changes.
2. Refresh timer/manual refresh → snapshot channels → `StreamMonitorService.CheckAllStreamsAsync` (up to 16 concurrent probes) → update status cache/history → audit offline/restore transitions → raise `StatusesUpdated`.
3. Source ingest → `MountPointStream.PublishAudio` → each listener’s bounded queue → per-listener writer. Stats are computed from mount counters and exposed via streaming stats JSON/XML and remote API.
4. Remote request → `RemoteApiServer` authenticates bearer token, checks role permission, calls `AppServices` methods that marshal mutations through the UI context when a UI is attached.

The UI and remote API never mutate a live collection returned from a snapshot; `GetChannelsSnapshot` and `GetStatusSnapshot` return copies.
