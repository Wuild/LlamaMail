[CmdletBinding()]
param(
    [ValidatePattern("^\d+\.\d+\.\d+([-.+][0-9A-Za-z.-]+)?$")]
    [string]$Version = "0.1.0",
    [ValidateSet("win-x64", "win-arm64")]
    [string]$Runtime = "win-x64",
    [string]$RepositoryUrl = "https://github.com/Wuild/LlamaMail",
    [string]$Channel = "",
    [string]$PackId = "",
    [switch]$DownloadPrevious
)

$ErrorActionPreference = "Stop"
$projectRoot = Split-Path -Parent $PSScriptRoot
$localDotnet = Join-Path $projectRoot ".dotnet\dotnet.exe"
$dotnet = if (Test-Path -LiteralPath $localDotnet) { $localDotnet } else { "dotnet" }
$project = Join-Path $projectRoot "src\LlamaMail\LlamaMail.csproj"
$publishDirectory = Join-Path $projectRoot "artifacts\publish\$Runtime\$Version"
$releaseDirectory = Join-Path $projectRoot "artifacts\releases\$Runtime"

if ([string]::IsNullOrWhiteSpace($Channel)) {
    $Channel = if ($Runtime -eq "win-x64") { "win" } else { $Runtime }
}
if ([string]::IsNullOrWhiteSpace($PackId)) {
    $PackId = if ($Runtime -eq "win-x64") { "LlamaMail" } else { "LlamaMail-$Runtime" }
}

New-Item -ItemType Directory -Path $publishDirectory -Force | Out-Null
New-Item -ItemType Directory -Path $releaseDirectory -Force | Out-Null

$toolRestoreSucceeded = $false
for ($attempt = 1; $attempt -le 3; $attempt++) {
    & $dotnet tool restore
    if ($LASTEXITCODE -eq 0) {
        $toolRestoreSucceeded = $true
        break
    }

    if ($attempt -lt 3) {
        Write-Warning "dotnet tool restore is busy; retrying ($attempt/3)."
        Start-Sleep -Seconds $attempt
    }
}
if (-not $toolRestoreSucceeded) { throw "dotnet tool restore failed after three attempts." }

if ($DownloadPrevious) {
    $downloadArguments = @(
        "tool", "run", "vpk", "--",
        "download", "github",
        "--repoUrl", $RepositoryUrl,
        "--outputDir", $releaseDirectory,
        "--channel", $Channel
    )
    if ($env:GITHUB_TOKEN) {
        $downloadArguments += @("--token", $env:GITHUB_TOKEN)
    }
    if ($Version.Contains("-")) {
        $downloadArguments += @("--pre")
    }
    & $dotnet @downloadArguments
    if ($LASTEXITCODE -ne 0) {
        Write-Warning "No previous native release was downloaded; a full package will still be produced."
    }
}

& $dotnet publish $project `
    --configuration Release `
    --framework net10.0-windows `
    --runtime $Runtime `
    --self-contained true `
    --output $publishDirectory `
    -p:Version=$Version
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }

& $dotnet tool run vpk -- pack `
    --packId $PackId `
    --packVersion $Version `
    --packDir $publishDirectory `
    --mainExe LlamaMail.exe `
    --runtime $Runtime `
    --channel $Channel `
    --outputDir $releaseDirectory `
    --packTitle LlamaMail `
    --packAuthors Wuild `
    --icon (Join-Path $projectRoot "src\LlamaMail\Assets\LlamaMail.ico") `
    --framework webview2 `
    --delta BestSpeed
if ($LASTEXITCODE -ne 0) { throw "Velopack packaging failed." }

Write-Host "Windows installer and update packages: $releaseDirectory"
