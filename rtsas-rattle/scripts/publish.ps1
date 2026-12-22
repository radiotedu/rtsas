[CmdletBinding()]
param(
    [ValidateSet('both', 'self-contained', 'framework-dependent')]
    [string]$Variant = 'both'
)

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$workspaceRoot = Split-Path -Parent $repoRoot
$dotnet = Join-Path $workspaceRoot '.dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) {
    $command = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $command) { throw '.NET SDK 10 is required.' }
    $dotnet = $command.Source
}
$project = Join-Path $repoRoot 'src\RtsasRattle.App\RtsasRattle.App.csproj'
$common = @('publish', $project, '-c', 'Release', '-r', 'win-x64', '-p:PublishSingleFile=true', '-p:DebugType=None', '-p:DebugSymbols=false')

if ($Variant -in @('both', 'self-contained')) {
    $out = Join-Path $repoRoot 'dist\win-x64'
    if (Test-Path $out) { Remove-Item -Recurse -Force $out }
    & $dotnet @common '--self-contained=true' '-p:IncludeNativeLibrariesForSelfExtract=true' '-p:EnableCompressionInSingleFile=true' '-o' $out
    if ($LASTEXITCODE -ne 0) { throw "Self-contained publish failed with exit code $LASTEXITCODE." }
}

if ($Variant -in @('both', 'framework-dependent')) {
    $out = Join-Path $repoRoot 'dist\framework-dependent'
    if (Test-Path $out) { Remove-Item -Recurse -Force $out }
    & $dotnet @common '--self-contained=false' '-o' $out
    if ($LASTEXITCODE -ne 0) { throw "Framework-dependent publish failed with exit code $LASTEXITCODE." }
}

Write-Host 'Publish complete.'
