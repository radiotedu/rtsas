# Third-party notices

## RTSAS (RadioTEDU Stream Application Suite)

- Repository: <https://github.com/radiotedu/rtsas>
- Reference commit: `0d2d5fc38dab2f07c899c76d78884f8f81ed573c`
- License: MIT (see [LICENSE](LICENSE))
- Copyright: RadioTEDU, Orçun Kılıç & Contributors

The original RTSAS application icon and MIT license are included in this port. The original checkout used for reference was not modified.

## Rattle

- Repository: <https://github.com/anthropics/rattle>
- Tooling commit: `3237c1496bb7566637d2bacf51c67d8c984d4e56`
- License: Apache License 2.0 (Anthropic PBC); see the [Rattle LICENSE at the pinned commit](https://github.com/anthropics/rattle/blob/3237c1496bb7566637d2bacf51c67d8c984d4e56/LICENSE).
- Rattle is an Anthropic research preview. This port uses the Rattle compiler toolchain to compile its own `main.rt` source and does not redistribute the Rattle compiler source. Rattle is not an official part of this community port.

## Wasmtime

- Package: `Wasmtime` 51.0.2 (NuGet)
- Project: <https://github.com/bytecodealliance/wasmtime>
- License: Apache-2.0 WITH LLVM-exception

Wasmtime executes the embedded Rattle WebAssembly module in-process in both the .NET and Rust hosts.

## Rust host crates

The Rust host (`rust-host/Cargo.lock`) uses crates including `eframe`/`egui` 0.38.1, `wasmtime` 51.0.2, `ureq` 3.6.0, `roxmltree`, `chrono`, `serde`/`serde_json`, `base64`, `sha2`, `hmac`, `pbkdf2`, `rand`, `anyhow`, `uuid`, `serde_repr`, `windows-sys` and `rfd`. Each crate is distributed under its own license; consult the package metadata in the lockfile. `wasmtime` is Apache-2.0 WITH LLVM-exception.

## .NET / Windows Desktop runtime

- .NET 10 SDK and runtime, Windows Forms: MIT license, Microsoft.
- The self-contained build redistributes the .NET runtime and Windows Desktop runtime under their included licenses.

## Test-only packages

- xUnit, Microsoft.NET.Test.Sdk and related test packages are used only by the test project; see their NuGet package metadata for licenses.

## Screenshots and demo data

All screenshots in [docs/screenshots](docs/screenshots) are from this application. The demo feed data is synthetic and generated locally.
