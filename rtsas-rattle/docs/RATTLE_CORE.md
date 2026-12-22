# Rattle core

## Pinned tooling

- Rattle checkout used for the compiler/tooling: `anthropics/rattle` commit `3237c1496bb7566637d2bacf51c67d8c984d4e56`.
- Rattle WebAssembly compiler package: `rattle-wasm-v0.1.0-x86_64-linux` in the workspace `.rattle-wasm` folder.
- Rattle runtime language home: `.rattle/rattle-x86_64-linux`.
- WASM runtime: NuGet `Wasmtime` **51.0.2**, hosted in-process from the .NET app.
- App SDK: .NET **10.0.402**.

Rattle is licensed under Apache-2.0 (Anthropic PBC); the [LICENSE at the pinned commit](https://github.com/anthropics/rattle/blob/3237c1496bb7566637d2bacf51c67d8c984d4e56/LICENSE) is present upstream. This port does not redistribute the Rattle compiler or its source; it redistributes its own compiled policy module. See [THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md).

## Source and build

Source: [src/RtsasRattle.Core/src/main.rt](../src/RtsasRattle.Core/src/main.rt)

Compiled output: [src/RtsasRattle.Core/dist/rtsas-rattle-core.wasm](../src/RtsasRattle.Core/dist/rtsas-rattle-core.wasm)

The compiler binaries are Linux ELF; on Windows they are run through Docker:

```powershell
./scripts/build-rattle-core.ps1
```

which runs (from the workspace root):

```text
docker run --rm -v "<workspace>:/work" -e RATTLE_HOME=/work/.rattle/rattle-x86_64-linux \
  ubuntu:24.04 /work/.rattle-wasm/rattle-wasm-v0.1.0-x86_64-linux/bin/rattle-wasm-build \
  /work/rtsas-rattle/src/RtsasRattle.Core/src/main.rt \
  /work/rtsas-rattle/src/RtsasRattle.Core/dist/rtsas-rattle-core.wasm
```

The compiled module is embedded in the app as the resource `RtsasRattle.Core.rtsas-rattle-core.wasm`. The host loads it once at startup and verifies `health` → `rtsas-rattle-core/0.1.0`.

## Protocol

One request per line, fields separated by `\t`:

```text
command<TAB>field1<TAB>field2...
```

Response lines:

```text
ok<TAB>payload
error<TAB>message
```

Arbitrary text fields are passed as **lowercase hex-encoded UTF-8** (for example `Hex("hello") = "68656c6c6f"`). Numeric/boolean fields are plain decimal text. Empty trailing text fields are represented by a trailing tab and are preserved (the Rattle reader strips only `\r`/`\n`, not tabs).

Host imports supplied to the WASM module:

- `sys.read(fd, ptr, size)` — stdin bytes from the host input queue
- `sys.write(fd, ptr, size)` — stdout; the host buffers until newline and enqueues one response line
- `sys.report(ptr, size)` — stderr diagnostics (kept in a bounded buffer)
- `rattle.abort(kind)`, `rattle.trap(ptr, size)`, `rattle.remainder(a, b)`

`RattleCore.Invoke` is strictly single-flight via `_requestLock`. `_sync` protects queues and is used with `Monitor.Wait`; because `Monitor.Wait` releases the lock, the separate gate is required to prevent a concurrent caller from consuming another caller’s response. This was the root cause of a real race found by the concurrent demo tests.

## Commands

| Command | Purpose |
| --- | --- |
| `health` | Core version string |
| `normalize-mount` | Normalize a mount path |
| `mount-alias` | Resolve mount aliases (case, duplicate slashes, trailing slash) |
| `content-profile` | Audio profile (format, bitrate, sample rate, channels) from MIME/audio info |
| `format-from-mime` | Human-readable format label |
| `audio-info` | Parse `audio_info` key/value metadata |
| `bitrate-parse` | Parse `icy-br`-style bitrate strings |
| `icy-frame` | Build an ICY metadata frame |
| `listener-admission` | Allow/deny a listener against the mount limit |
| `ip-location` | Classify loopback / local / remote client address |
| `rbac` | Check a role mask against a permission |
| `role-mask` | Compute a role permission mask |
| `channel-validate` | Validate channel fields |
| `probe-plan` | Ordered monitoring probes for a server type |
| `format-duration` | Format seconds as `HH:MM:SS` / `MM:SS` |
| `icecast-source-match` | Select the right Icecast source for a target mount |
| `csv-field-hex` | CSV-safe escaped field (hex) |
| `sanitize-header-hex` | Safe header value (hex, max length) |
| `tinyice-name` | Friendly channel name from a TinyIce mount path |

All commands have a matching managed reference implementation in `RattleReference.cs`. `RattleParityTests` asserts the compiled core and the reference return the same results for representative inputs.

## Fallback and observability

`RattleDecisions` catches transport failures, retires the faulted core, records the error and uses the managed reference. The About page shows active/fallback state, version, fallback count and core errors; the `RATTLE`/`FALLBACK` header pill reflects the current state. On a fault, the error is also written to the audit log.

The core is intentionally pure: no sockets, files, UI, timers or cryptographic operations. Those remain in the host and are covered by the host’s own tests.
