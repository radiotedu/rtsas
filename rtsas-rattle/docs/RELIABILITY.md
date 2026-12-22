# Reliability notes

This port deliberately replaces the original listener pipeline and fixes crash sources found during the port. The summary below maps symptoms to changes and tests.

| Original risk / failure | Change in this port | Verification |
| --- | --- | --- |
| Listener growth caused thread-pool starvation and hangs: listener writes used blocking waits on pool threads / unbounded work | Each listener now has one async writer task and a bounded `Channel<byte[]>` queue (`BoundedByteQueue`). Source publish only enqueues; a slow/full queue disconnects that listener only. | `SlowListener_IsDropped_Without_Blocking_Source_Or_Fast_Listener` (deterministic stalling network stream), `ConcurrentListenerChurn_DoesNotCrashOrLeak` |
| A slow listener could hold up the source and all other listeners | Per-listener writer and bounded queue; source `PublishAudio` never awaits a socket write. Queue overflow is isolated. | same deterministic test: fast listener receives all bytes, source stays online |
| Old source closing could take a replacement source offline | Source session generations: an old session’s completion only clears state if it is still the current generation; replacement cancels the old session and disconnects its listeners. | `SourceReplacement_OldCloseDoesNotTakeNewSourceOffline` |
| Listener limit not enforced or races | Rattle `listener-admission` + per-mount `MaxListenersPerMount` (default 2000); rejected listener gets HTTP 503 before the stream starts. | `ListenerLimit_Returns503_AndDoesNotLeakCount` |
| HTTP request parser discarded bytes after the header terminator in the same TCP read; remote API login bodies and encoder handshake+first audio could be lost | `HttpRequestReader` keeps the leftover bytes and callers consume them as body/first audio. | streaming test now sends handshake and first audio frame in one write; remote API end-to-end test |
| Malformed/oversized headers could hang or crash the server | Header size and time limits (`HeaderTimeout`, default 10s), invalid requests rejected, accept loop continues. | `SlowOrOversizedHeaders_Rejected_WithoutTakingServerDown` |
| Concurrent policy calls could pair the wrong Rattle response with a request | Dedicated `_requestLock` held across the entire WASM request/response exchange (because `Monitor.Wait` releases `_sync`). This was caught by the demo/network tests: a concurrent `probe-plan` could receive `"1"` from `icecast-source-match`, yielding a wrong plan/profile. | repeated `MockStreamServer_CheckAllStreams_Concurrently_IsReliable`, demo feed profile assertions, full suite repeated |
| Rattle faults/timeouts would take down the app | `RattleDecisions` records the fault, retires the core and falls back to the managed reference; About page shows state; fallback count is exposed. | parity tests exercise both implementations; fallback path is exercised on core errors |
| Config save regenerated channel GUIDs, breaking history/status identity | `ConfigStorageService` and `StreamChannel.Clone` preserve IDs on save; duplicate operations explicitly request new IDs. | `Config_RoundTrip_Preserves_Channel_Identity_And_Encrypts_Secrets` |
| Secrets stored in plaintext or passwords compared with `==` | DPAPI (`ProtectedData`) for secrets at rest; PBKDF2-SHA256 100k iterations with per-password salt; fixed-time comparison for auth. | `SecurityHelper_Hash_Verify_And_Dpapi_RoundTrip`, config test checks the raw JSON does not contain secrets |
| UI events raised from background threads caused cross-thread crashes | `SafeUi` marshals through the captured WinForms synchronization context; pages refresh from snapshots. | off-screen render of all pages with populated demo data; no UI exception |
| Unhandled UI exceptions / zero-size custom painting | Global `Application.ThreadException` + unhandled exception handlers write `crash.log`; `RoundRect` and `RoundedPanel` guard zero/negative sizes (the 700px desktop exposed a zero-height analytics panel). | UI render harness logged no exceptions; crash log absent |
| High-DPI layout clipping | Explicit `DpiUnaware` mode with logical-pixel layout; earlier PerMonitorV2 run showed clipped headers/buttons/metrics at 150% scaling. | all pages re-rendered at the actual desktop size |
| Sidebar showed horizontal/vertical scrollbars and hid Remote Console at the real desktop height (found in a live CUA check) | Compacted navigation buttons to 40px with tighter margins so all nine items fit; Remote Console is visible and no scrollbars appear at 1280×672 logical pixels. | live CUA screenshot + off-screen render at 1280×672 |
| Analytics **Probe latency** chart was blank because its 112px row left a plot area below the 20px draw threshold | Analytics now sits in a vertically scrollable panel with a 646px minimum content height; the latency row is restored to 156px and all three charts draw at full height. | off-screen render at 1280×672 shows the latency chart |
| Ogg/FLAC streams got ICY metadata injected incorrectly | `MountPointStream` only injects ICY for MP3/AAC; Ogg/FLAC pass through untouched. | `IcyInjection_AndOggPassthrough` |
| Remote API required an administrator URL reservation | Custom `TcpListener` HTTP server; no `HttpListener` prefix/ACL. | `RemoteApi_EndToEnd_Login_List_Add_Delete` |
| Admin endpoints exposed / header injection in stats XML | Admin endpoints require Basic admin credentials; source auth is constant-time; header values sanitized; XML/JSON output escaped. | `FullLifecycle_StatsMetadataAndAdminAuth`, streaming tests with special passwords/XML escaping |

## Test suite

Run `./scripts/test.ps1` (or the `dotnet test` command in the README). The suite currently has **52 tests**:

- **RattleParityTests** — compiled Rattle core is active and matches the managed reference for every policy command.
- **StreamingServerTests** — lifecycle, stats/admin auth, ICY vs Ogg, slow-listener isolation, listener limit, source replacement, concurrent churn, malformed headers, special passwords/XML escaping.
- **ServicesTests** — security helpers, config round-trip and secret redaction, TinyIce import, all monitor parsers, demo source/profile matching, stream history, remote API login/list/add/delete, demo feed, mock JSON/concurrent probes, version helpers.

The suite was run repeatedly after the Rattle request-lock fix (three consecutive full runs, all 52 passing).

A live Computer Use pass on the published build additionally verified the About page (`Active · rtsas-rattle-core/0.1.0`, fallback 0, core errors none), started the demo feed (5/5 channels online), and inspected Channels, Listeners, Analytics and Remote API. That pass found and led to fixes for the sidebar overflow and the blank probe-latency chart described in the table above.

## Known limitations

- Windows x64 only; no installer wizard project.
- Demo feed is loopback-only and intentionally tiny; it is not a production encoder/streaming server.
- Remote API is plain HTTP and should be firewalled or fronted by TLS for untrusted networks.
- The app is not code-signed.
- Rattle is a research preview; the policy boundary is not a substitute for a security audit of the host.
- `crash.log` is written next to the data directory when an unhandled exception occurs; inspect it first when reporting a problem.
