[CmdletBinding()]
param(
    [string]$WorkspaceRoot = (Join-Path $PSScriptRoot '..\..')
)

$ErrorActionPreference = 'Stop'
$WorkspaceRoot = (Resolve-Path $WorkspaceRoot).Path
$rattleHome = Join-Path $WorkspaceRoot '.rattle\rattle-x86_64-linux'
$wasmHome = Join-Path $WorkspaceRoot '.rattle-wasm\rattle-wasm-v0.1.0-x86_64-linux'
$source = Join-Path $WorkspaceRoot 'rtsas-rattle\src\RtsasRattle.Core\src\main.rt'
$output = Join-Path $WorkspaceRoot 'rtsas-rattle\src\RtsasRattle.Core\dist\rtsas-rattle-core.wasm'

foreach ($path in @($rattleHome, $wasmHome, $source)) {
    if (-not (Test-Path $path)) {
        throw "Required path not found: $path. Restore the pinned Rattle toolchains (see docs/RATTLE_CORE.md)."
    }
}
if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
    throw 'Docker is required to run the Linux Rattle toolchain on Windows.'
}

& docker run --rm `
    -v "${WorkspaceRoot}:/work" `
    -e RATTLE_HOME=/work/.rattle/rattle-x86_64-linux `
    ubuntu:24.04 `
    /work/.rattle-wasm/rattle-wasm-v0.1.0-x86_64-linux/bin/rattle-wasm-build `
    /work/rtsas-rattle/src/RtsasRattle.Core/src/main.rt `
    /work/rtsas-rattle/src/RtsasRattle.Core/dist/rtsas-rattle-core.wasm

if ($LASTEXITCODE -ne 0) {
    throw "Rattle build failed with exit code $LASTEXITCODE."
}
if (-not (Test-Path $output)) {
    throw "Rattle build did not produce $output."
}
Write-Host "Rattle core built: $output"
