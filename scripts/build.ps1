[CmdletBinding()]
param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug"
)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $PSScriptRoot
$localDotnet = Join-Path $projectRoot ".dotnet\dotnet.exe"
$dotnet = if (Test-Path -LiteralPath $localDotnet) { $localDotnet } else { "dotnet" }
$project = Join-Path $projectRoot "src\LlamaMail\LlamaMail.csproj"

& $dotnet restore $project
if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed." }

& $dotnet build $project --configuration $Configuration --no-restore
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed." }
