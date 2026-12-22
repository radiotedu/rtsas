# RTSAS Rattle Edition

A native Windows desktop port of [RadioTEDU RTSAS](https://github.com/radiotedu/rtsas), with a verified **Rattle** decision core and a rewritten, more reliable listener pipeline.

![RTSAS Rattle Edition overview](docs/screenshots/Overview.png)

The screenshots in [docs/screenshots](docs/screenshots) were rendered from the running app using its built-in demo feed.

## What “Rattle” means here

Rattle is Anthropic’s research-preview verified programming language. It currently targets x86-64 Linux and has no Windows UI or networking stack. This port therefore uses a deliberate hybrid boundary:

- **Rattle core** — [src/RtsasRattle.Core/src/main.rt](src/RtsasRattle.Core/src/main.rt) is compiled with the Rattle toolchain to WebAssembly. It owns the deterministic policy: mount normalization, aliases, audio profiles, ICY framing, listener admission, RBAC masks, channel validation, probe plans, source matching, CSV/header safety and TinyIce names.
- **.NET 10 WinForms host** — the native Windows UI, TCP sockets, HTTP probes, DPAPI, PBKDF2, persistence, timers and process lifecycle live here. The compiled Rattle WebAssembly is executed **in-process** through Wasmtime 51.0.2; there is no browser, Node.js or JavaScript runtime dependency.
- **Managed reference fallback** — if the WASM core faults or times out, the same policy is evaluated by the managed reference implementation and the app records the fallback. The app keeps working.

> Rattle is a research preview, not a security-audited production boundary. This is a community port and is not an official Anthropic product. The host, not Rattle, owns sockets, secrets and UI state.

GitHub’s language bar lists this folder as **C#** because the WinForms host is the larger codebase (about 13,000 lines of C#). The Rattle core is about 880 lines of `.rt`, compiled to a ~253 KB WebAssembly module; the host owns UI, sockets and persistence, while Rattle owns the pure policy. The compiled core is real and active — the About page reports its version and fallback count.

## Features

- **Monitoring** — Icecast status JSON and admin XML, SHOUTcast v1 (`/7.html`) and v2 JSON, direct ICY probes, explicit server type or automatic probe plans.
- **Embedded streaming server** — Icecast-compatible source ingest (`SOURCE`/`PUT`), listener endpoints, ICY metadata injection for MP3/AAC, Ogg/FLAC pass-through without ICY injection, burst, source passwords, per-mount listener limits, slow-listener isolation and live stats.
- **Native Windows UI** — Overview, Channels, Listeners, Analytics, Remote API, Audit, Settings and About pages; dark/light themes; tray/minimize support; English UI.
- **Listener management** — inspect connected clients, kick selected listeners, copy IPs, export CSV and view remote admin listeners.
- **24-hour analytics** — listener/bandwidth/latency history, charts, metric cards and CSV export.
- **Remote control** — built-in HTTP API with bearer sessions, RBAC, login rate limiting, stream refresh, add/delete channel, listener/history/audit access; plus the **Remote Console** client in the same executable (`--remote`).
- **Demo feed** — **Start demo** on Overview starts a loopback-only mock Icecast/SHOUTcast server on `127.0.0.1:8000` and adds five demo channels (Icecast MP3/AAC+/FLAC, SHOUTcast v2/v1). Stop it again from the same button.
- **Imports** — TinyIce JSON import, plus read-only import of a legacy RTSAS `config.json`.
- **Security and operations** — DPAPI-protected secrets, PBKDF2-SHA256 password hashes, constant-time secret checks, trusted proxies, atomic configuration saves, audit log, crash log and update information check (no automatic install).
- **Reliability** — per-listener async writers with bounded queues; slow clients are dropped without blocking the source or other listeners; source-session generations prevent stale closes from taking a replacement source offline; HTTP request bytes are preserved across header parsing; Rattle requests are strictly single-flight; UI exceptions are marshalled and logged.

See [docs/FEATURE_PARITY.md](docs/FEATURE_PARITY.md) for the feature-by-feature comparison with upstream RTSAS, and [docs/RELIABILITY.md](docs/RELIABILITY.md) for the crash fixes.

## Run it

Two builds are included:

| Build | Executable | Size | Requires |
| --- | --- | ---: | --- |
| Self-contained (recommended) | [dist/win-x64/RTSAS-Rattle.exe](dist/win-x64/RTSAS-Rattle.exe) | about 55 MB | Windows 10/11 x64; nothing else |
| Framework-dependent | [dist/framework-dependent/RTSAS-Rattle.exe](dist/framework-dependent/RTSAS-Rattle.exe) | about 22 MB | .NET 10 Desktop Runtime |

The self-contained executable embeds the Wasmtime native library. On first launch the single-file host extracts it under the user’s temporary `.net` folder; this is normal .NET single-file behavior.

Optional command-line flags:

```text
RTSAS-Rattle.exe                         start the desktop application
RTSAS-Rattle.exe --data-dir <folder>     use a portable data directory
RTSAS-Rattle.exe --remote                open the Remote Console login client
```

### First-run checklist

1. Start the app. The default data directory is `%APPDATA%\RTSAS-Rattle` (`config.json`, `audit_logs.json`, `history_24h.json`, `crash.log`). Use `--data-dir` to keep everything in a folder you choose.
2. **Change the default credentials** in Settings and on the Remote API page. Fresh installs use upstream defaults: master/admin/source password `hackme`; remote users `admin` / `hackme` (SuperAdmin) and `viewer` / `viewer123` (Standard Viewer).
3. Add a channel on Channels, or press **Start demo** on Overview to explore every monitoring protocol locally.
4. Default listeners: streaming server `11154`, Remote API `8080`. The demo feed uses `8000` and binds only to loopback.

Remote API routes (JSON, token bearer):

- `POST /api/auth/login`
- `GET /api/streams`
- `GET /api/streams/{id}/history`
- `GET /api/streams/{id}/listeners`
- `POST /api/streams/refresh`
- `POST /api/streams/manage` (add/delete; SuperAdmin)
- `GET /api/audit`

The API uses a custom `TcpListener` HTTP implementation rather than `HttpListener`, so it does not require an administrator URL reservation. It is plain HTTP: do not expose it to untrusted networks without a firewall or TLS reverse proxy.

## Build from source

Requirements:

- Windows 10/11 x64, .NET SDK **10.0.402** (see [global.json](global.json)); this checkout used `.dotnet/dotnet.exe`.
- NuGet access for `Wasmtime` 51.0.2 and the test packages.
- Docker (only when rebuilding the Rattle WebAssembly core; the prebuilt core is checked in at [src/RtsasRattle.Core/dist/rtsas-rattle-core.wasm](src/RtsasRattle.Core/dist/rtsas-rattle-core.wasm)).
- Rattle compiler toolchains in the workspace: `.rattle/rattle-x86_64-linux` and `.rattle-wasm/rattle-wasm-v0.1.0-x86_64-linux` (the Linux binaries are run through Docker `ubuntu:24.04`).

```powershell
./scripts/build.ps1          # build the WinForms app
./scripts/test.ps1           # all automated tests
./scripts/publish.ps1        # rebuild both dist variants
./scripts/build-rattle-core.ps1   # recompile main.rt -> dist/rtsas-rattle-core.wasm (Docker)
```

Manual equivalents:

```powershell
.\.dotnet\dotnet.exe build rtsas-rattle\src\RtsasRattle.App\RtsasRattle.App.csproj -c Release
.\.dotnet\dotnet.exe test  rtsas-rattle\src\RtsasRattle.Tests\RtsasRattle.Tests.csproj -c Release
.\.dotnet\dotnet.exe publish rtsas-rattle\src\RtsasRattle.App\RtsasRattle.App.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o rtsas-rattle\dist\win-x64
```

### Verification performed

- **52 automated tests pass** (repeated runs after the concurrency fix): Rattle/managed parity for every policy command, streaming server lifecycle, listener isolation, listener limits, source replacement, concurrent listener churn, malformed/oversized headers, ICY/Ogg handling, monitor parsers, DPAPI/PBKDF2/config round-trip, TinyIce import, 24-hour history, demo feed profile checks, and an end-to-end remote API login/add/delete flow.
- Every page was rendered off-screen at the actual desktop size, including a populated run using the demo feed; no UI exceptions or crash log entries were produced.
- The published self-contained executable was launched and checked over HTTP for streaming stats, remote API login and stream listing.
- A live Computer Use pass on the published build confirmed the About page reports **Active · rtsas-rattle-core/0.1.0, Fallback count: 0, Core errors: none**, started the demo feed (5/5 channels online), and inspected Channels, Listeners, Analytics and Remote API. That live check exposed and led to fixes for sidebar overflow at the real desktop height and a blank probe-latency chart.

The Rattle-specific boundary, build pin and protocol are documented in [docs/RATTLE_CORE.md](docs/RATTLE_CORE.md). Architecture and reliability notes are in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) and [docs/RELIABILITY.md](docs/RELIABILITY.md).

## Known limitations / intentional differences

- Windows x64 only; the UI is WinForms, not a browser app.
- The original installer wizard project was not ported. The app is a portable executable; configuration, ports and imports are handled in-app on first run.
- The UI uses logical-pixel rendering (`DpiUnaware`) so the custom layout stays consistent on scaled displays; on high-DPI monitors Windows may slightly blur the window. This is a deliberate tradeoff for predictable native layout.
- The update check only reports whether upstream has a newer release; it never downloads or installs automatically.
- Remote API transport is plain HTTP; use it on trusted networks or put TLS in front of it.
- Rattle is a research preview and this hybrid is not an official Anthropic product. The Rattle boundary covers pure policy, not UI, sockets or cryptography.

## Repository layout

```text
rtsas-rattle/
  src/RtsasRattle.Core/        Rattle source + compiled WASM core
  src/RtsasRattle.App/         .NET 10 WinForms app and services
  src/RtsasRattle.Tests/       xUnit tests
  docs/                        architecture, reliability, parity, Rattle core, screenshots
  scripts/                     build, test, publish and Rattle-core rebuild helpers
  dist/                        self-contained and framework-dependent executables
```

## Credits and license

Upstream RTSAS is MIT-licensed (see [LICENSE](LICENSE)); its copyright and license are preserved. Rattle is an Anthropic research project used here as a compiler/runtime toolchain; this port is independent. Third-party details are in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
