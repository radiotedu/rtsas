# RTSAS Rattle — Rust host

A native Rust + egui desktop host for RTSAS Rattle Edition. It uses the same
verified Rattle WebAssembly policy core as the .NET 10 WinForms host, which is
still kept at [../src/RtsasRattle.App](../src/RtsasRattle.App).

![Rust host overview](../docs/screenshots/rust-Overview.png)

Screenshots in [../docs/screenshots](../docs/screenshots) were rendered from the
running Rust host with its built-in demo feed and the embedded streaming and
remote API servers enabled.

## Status

This is the first Rust host cut. The monitoring, streaming, remote API, policy,
persistence and UI paths below have been exercised live on Windows x64. The
original C# host remains in the repository and is still the host to use for the
few items listed under [Not yet ported](#not-yet-ported).

### What works

- **Rattle policy core** — the pinned Rattle WASM module is embedded in the
  executable and runs in-process through Wasmtime 51.0.2. A dedicated worker
  thread serializes requests; the About page shows the active core version,
  fallback count and errors. `--check-rattle` reports
  `core_in_use=true version=rtsas-rattle-core/0.1.0 error= fallback=0`.
- **Monitoring** — Icecast status JSON and admin XML, SHOUTcast v1 and v2, and
  direct ICY probes, with the probe plan supplied by the Rattle core. The
  current build uses HTTP monitoring endpoints only (see limitations).
- **Embedded streaming server** — `SOURCE`/`PUT` source ingest, listener
  playback (`GET`/`HEAD`), ICY metadata injection for non-Ogg streams, Ogg
  header capture, FLAC/AAC pass-through, a 256 KB burst buffer, source-session
  generations, per-mount listener limits, slow-listener isolation, source/admin
  passwords, public Icecast-style JSON/XML stats, metadata updates,
  listclients and killclient admin endpoints.
- **Remote API** — bearer-token login with 12-hour sessions, fixed-window login
  rate limiting, RBAC, `/api/streams`, history, listeners, refresh, add/delete
  channel management and audit endpoints. Add/delete/refresh commands are
  routed to the UI thread and persisted with the host configuration.
- **Desktop UI** — Overview, Channels, Listeners, Analytics, Remote API, Audit,
  Settings and About pages; dark/light theme; channel add/edit/duplicate/delete/
  pause; analytics charts and CSV export; settings editing; Rattle restart and
  diagnostics.
- **Demo feed** — `--demo` (or Start demo on Overview) starts the loopback mock
  Icecast/SHOUTcast server on `127.0.0.1:8000` and adds five demo channels.
- **Data and security** — same default data folder as the C# host
  (`%APPDATA%\RTSAS-Rattle`), DPAPI-protected secrets, PBKDF2-SHA256 password
  hashes, atomic config writes, audit log and 24-hour history.

### Not yet ported

The following C# host features are not implemented in this Rust cut:

- the standalone **Remote Console** client (`--remote`)
- TinyIce JSON import and legacy RTSAS config import UI
- remote-user create/edit/delete UI (the Rust Remote API page lists users)
- listener kick button on the Listeners page (the streaming server still
  exposes `/admin/killclient`)
- tray/minimize-to-tray, close-to-tray and offline notifications
- crash log and upstream update check
- window geometry persistence
- dedicated Rust unit-test suite (verification above is live integration/manual; the .NET test suite still covers the shared Rattle policy)
- HTTPS monitoring in the bundled `ureq` configuration (the streaming server
  and Remote API are plain HTTP, matching upstream; use a TLS reverse proxy for
  remote access)

The Rattle core, monitoring, embedded streaming server, remote API, main UI
pages, analytics, audit, settings, persistence and demo feed are the verified
core of this cut.

## Run it

The release build is at [../dist/rust-win-x64/RTSAS-Rattle-RS.exe](../dist/rust-win-x64/RTSAS-Rattle-RS.exe).
It is self-contained and needs no Rust toolchain, .NET runtime or Node.js.

```text
RTSAS-Rattle-RS.exe                         start the Rust desktop host
RTSAS-Rattle-RS.exe --data-dir <folder>     use a portable data directory
RTSAS-Rattle-RS.exe --demo                  start the loopback demo feed on launch
RTSAS-Rattle-RS.exe --page <name>           open overview, channels, listeners,
                                             analytics, remote-api, audit,
                                             settings or about
RTSAS-Rattle-RS.exe --check-rattle          print Rattle core status and exit
```

The default data folder is `%APPDATA%\RTSAS-Rattle`, shared with the C# host.
Do not run both hosts on the same data folder and ports at the same time; use
`--data-dir` for isolated tests. Default ports are streaming `11154` and
Remote API `8080`; the demo feed uses `8000` on loopback.

## Build from source

Requirements: Windows 10/11 x64, Rust 1.97.1 (`rustup` default
`x86_64-pc-windows-msvc`), the MSVC Build Tools, and access to crates.io. The
Rattle WASM core is already checked in at
[../src/RtsasRattle.Core/dist/rtsas-rattle-core.wasm](../src/RtsasRattle.Core/dist/rtsas-rattle-core.wasm)
and is embedded at compile time.

```powershell
cd rust-host
cargo build --release
.\target\release\RTSAS-Rattle-RS.exe
```

Or from the `rtsas-rattle` folder:

```powershell
.\scripts\build-rust-host.ps1
```

The script copies the release executable into `dist/rust-win-x64`.

## Verification performed

- `cargo check` and `cargo build --release` complete on Windows x64.
- `--check-rattle` reports the Rattle core active (`rtsas-rattle-core/0.1.0`),
  fallback 0, no error.
- The demo feed shows 5/5 channels online (Icecast MP3/AAC+/FLAC, SHOUTcast
  v2/v1) with live listeners and traffic in the Rust UI.
- A live SOURCE session returned `HTTP/1.0 200 OK`, appeared in
  `/status-json.xsl`, and an ICY listener received the expected headers,
  `icy-metaint: 8192` and the injected `StreamTitle='Test Song'` metadata.
- Admin metadata, `/admin/listclients` JSON and source-close offline behavior
  were exercised against the embedded streaming server.
- Remote API login (`admin`/`hackme`), streams, audit, history, listeners,
  refresh, add channel and delete channel were exercised live.
- An embedded-streaming channel added through the Remote API was picked up by
  the monitor as online at 128 kbps MP3, and its listener was returned by
  `GET /api/streams/{id}/listeners`.
- The Rust screenshots are 1942×1030 captures of the running maximized window.

## Architecture

```text
rust-host/
  src/main.rs        eframe entry point and --check-rattle / --page flags
  src/app.rs         AppState, refresh worker, demo, services, remote commands
  src/ui.rs          egui pages, charts, dialogs, theme
  src/rattle.rs      Wasmtime host, worker thread, RattleDecisions wrappers
  src/monitor.rs     Icecast/SHOUTcast/direct HTTP probes and parsers
  src/streaming.rs   embedded ingest/listener streaming server + stats/admin
  src/remote_api.rs  HTTP API, sessions, RBAC, snapshot bridge, commands
  src/demo.rs        loopback mock Icecast/SHOUTcast feed
  src/config.rs      DPAPI/PBKDF2 config loading and atomic saves
  src/security.rs    DPAPI, PBKDF2, constant-time comparisons
  src/storage.rs     audit log and 24-hour history persistence
  src/model.rs       JSON-compatible models and defaults
```

The boundary is the same as the C# host: Rattle owns pure deterministic policy
(mounts, audio profiles, ICY framing, listener admission, RBAC, validation,
probe order, CSV/header safety, TinyIce naming); the Rust host owns UI, TCP
sockets, HTTP, DPAPI, persistence and lifecycle.

Rattle requests are single-flight and guarded by a timeout. If the core faults
or times out, the host falls back to the managed policy reference and records
the fallback count/error; the About page and sidebar expose that state.

## Credits and license

Upstream RTSAS is MIT-licensed. Rattle is Anthropic’s research-preview
programming language/toolchain (Apache-2.0; the pinned toolchain is documented
in [../docs/RATTLE_CORE.md](../docs/RATTLE_CORE.md)). This Rust host is an
independent port and is not an official Anthropic product.
