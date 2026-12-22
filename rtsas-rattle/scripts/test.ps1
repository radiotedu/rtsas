$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$workspaceRoot = Split-Path -Parent $repoRoot
$dotnet = Join-Path $workspaceRoot '.dotnet\dotnet.exe'
if (-not (Test-Path $dotnet)) {
    $command = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $command) { throw '.NET SDK 10 is required.' }
    $dotnet = $command.Source
}
& $dotnet test (Join-Path $repoRoot 'src\RtsasRattle.Tests\RtsasRattle.Tests.csproj') -c Release
if ($LASTEXITCODE -ne 0) { throw "Tests failed with exit code $LASTEXITCODE." }
