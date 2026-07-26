[CmdletBinding()]
param()

$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Drawing

$projectRoot = Split-Path -Parent $PSScriptRoot
$assetsDirectory = Join-Path $projectRoot "src\LlamaMail\Assets"
$sourceAssetsDirectory = Join-Path $projectRoot "assets\source"

function New-MultiResolutionIcon {
    param(
        [Parameter(Mandatory)]
        [string]$Source,
        [Parameter(Mandatory)]
        [string]$Destination,
        [Parameter(Mandatory)]
        [int[]]$Sizes
    )

    $sourceImage = [System.Drawing.Image]::FromFile($Source)
    try {
        $images = foreach ($size in $Sizes) {
            $bitmap = New-Object System.Drawing.Bitmap $size, $size,
                ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
            try {
                $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
                try {
                    $graphics.Clear([System.Drawing.Color]::Transparent)
                    $graphics.CompositingMode =
                        [System.Drawing.Drawing2D.CompositingMode]::SourceCopy
                    $graphics.CompositingQuality =
                        [System.Drawing.Drawing2D.CompositingQuality]::HighQuality
                    $graphics.InterpolationMode =
                        [System.Drawing.Drawing2D.InterpolationMode]::HighQualityBicubic
                    $graphics.SmoothingMode =
                        [System.Drawing.Drawing2D.SmoothingMode]::HighQuality
                    $graphics.PixelOffsetMode =
                        [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
                    $graphics.DrawImage($sourceImage, 0, 0, $size, $size)
                }
                finally {
                    $graphics.Dispose()
                }

                $stream = New-Object System.IO.MemoryStream
                $bitmap.Save($stream, [System.Drawing.Imaging.ImageFormat]::Png)
                ,$stream.ToArray()
                $stream.Dispose()
            }
            finally {
                $bitmap.Dispose()
            }
        }

        $output = [System.IO.File]::Open(
            $Destination,
            [System.IO.FileMode]::Create,
            [System.IO.FileAccess]::Write)
        $writer = New-Object System.IO.BinaryWriter $output
        try {
            $writer.Write([uint16]0)
            $writer.Write([uint16]1)
            $writer.Write([uint16]$images.Count)

            $offset = 6 + (16 * $images.Count)
            for ($index = 0; $index -lt $images.Count; $index++) {
                $size = $Sizes[$index]
                $payload = $images[$index]
                $iconDimension = if ($size -ge 256) { 0 } else { $size }
                $writer.Write([byte]$iconDimension)
                $writer.Write([byte]$iconDimension)
                $writer.Write([byte]0)
                $writer.Write([byte]0)
                $writer.Write([uint16]1)
                $writer.Write([uint16]32)
                $writer.Write([uint32]$payload.Length)
                $writer.Write([uint32]$offset)
                $offset += $payload.Length
            }

            foreach ($payload in $images) {
                $writer.Write($payload)
            }
        }
        finally {
            $writer.Dispose()
            $output.Dispose()
        }
    }
    finally {
        $sourceImage.Dispose()
    }
}

New-MultiResolutionIcon `
    -Source (Join-Path $assetsDirectory "llama.png") `
    -Destination (Join-Path $assetsDirectory "LlamaMail.ico") `
    -Sizes @(16, 24, 32, 48, 64, 128, 256)

New-MultiResolutionIcon `
    -Source (Join-Path $sourceAssetsDirectory "llamatray.png") `
    -Destination (Join-Path $assetsDirectory "LlamaMailTray.ico") `
    -Sizes @(16, 20, 24, 32, 48, 64, 128, 256)

Write-Host "Generated LlamaMail.ico and LlamaMailTray.ico."
