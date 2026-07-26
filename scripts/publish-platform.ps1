[CmdletBinding()]
param(
    [ValidateSet("linux-x64", "linux-arm64", "osx-arm64")]
    [string]$Runtime = "linux-x64",
    [ValidatePattern("^\d+\.\d+\.\d+([-.+][0-9A-Za-z.-]+)?$")]
    [string]$Version = "0.1.0"
)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $PSScriptRoot
$localDotnet = Join-Path $projectRoot ".dotnet\dotnet.exe"
$dotnet = if (Test-Path -LiteralPath $localDotnet) { $localDotnet } else { "dotnet" }
$project = Join-Path $projectRoot "src\LlamaMail\LlamaMail.csproj"
$publishDirectory = Join-Path $projectRoot "artifacts\publish\$Runtime\$Version"

New-Item -ItemType Directory -Path $publishDirectory -Force | Out-Null

& $dotnet publish $project `
    --configuration Release `
    --framework net10.0 `
    --runtime $Runtime `
    --self-contained true `
    --output $publishDirectory `
    -p:Version=$Version `
    -p:UseAppHost=true `
    -p:PublishTrimmed=false
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed for $Runtime." }

Write-Host "Self-contained $Runtime publish: $publishDirectory"
if ($Runtime -eq "osx-arm64" -and -not $IsMacOS) {
    Write-Warning "The binaries are ready, but the signed .app/.pkg must be assembled on macOS."
}
