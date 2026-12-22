$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$hostDir = Join-Path $root 'rust-host'
$distDir = Join-Path $root 'dist\rust-win-x64'

Push-Location $hostDir
try {
    cargo build --release
    if ($LASTEXITCODE -ne 0) {
        throw 'cargo build --release failed'
    }

    New-Item -ItemType Directory -Force -Path $distDir | Out-Null
    $source = Join-Path $hostDir 'target\release\RTSAS-Rattle-RS.exe'
    $target = Join-Path $distDir 'RTSAS-Rattle-RS.exe'
    Copy-Item -LiteralPath $source -Destination $target -Force
    Write-Host "Rust host copied to $target"
} finally {
    Pop-Location
}
