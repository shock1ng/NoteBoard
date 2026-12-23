using namespace System.Drawing
using namespace System.Drawing.Drawing2D
using namespace System.Drawing.Imaging

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$assets = Join-Path (Split-Path -Parent $PSScriptRoot) 'Assets'
New-Item -ItemType Directory -Path $assets -Force | Out-Null
$mark = [Bitmap]::new((Join-Path $PSScriptRoot 'NoteBoard.png'))

function Write-Logo([string] $name, [int] $width, [int] $height, [int] $size, [switch] $Transparent) {
    $bitmap = [Bitmap]::new($width, $height, [PixelFormat]::Format32bppArgb)
    $graphics = [Graphics]::FromImage($bitmap)
    $tile = [GraphicsPath]::new()
    try {
        $graphics.SmoothingMode = [SmoothingMode]::AntiAlias
        $graphics.InterpolationMode = [InterpolationMode]::HighQualityBicubic
        $graphics.PixelOffsetMode = [PixelOffsetMode]::HighQuality
        $graphics.TranslateTransform($width / 2, $height / 2)
        if (!$Transparent) {
            # The Windows tile supplies contrast on both light and dark surfaces.
            $edge = 0.48 * $size
            $corner = 0.42 * $size
            $tile.AddArc(-$edge, -$edge, $corner, $corner, 180, 90)
            $tile.AddArc($edge - $corner, -$edge, $corner, $corner, 270, 90)
            $tile.AddArc($edge - $corner, $edge - $corner, $corner, $corner, 0, 90)
            $tile.AddArc(-$edge, $edge - $corner, $corner, $corner, 90, 90)
            $tile.CloseFigure()
            $graphics.FillPath([Brushes]::White, $tile)
        }

        # The pencil tip extends below the letter baseline. Center the letter mass optically.
        $drawWidth = if ($Transparent) { $size } else { 0.94 * $size }
        $drawHeight = $drawWidth * $mark.Height / $mark.Width
        $offset = if ($Transparent) { 0 } else { 0.032 * $size }
        $graphics.DrawImage($mark, [RectangleF]::new(-$drawWidth / 2, $offset - $drawHeight / 2, $drawWidth, $drawHeight))
        $bitmap.Save((Join-Path $assets $name), [ImageFormat]::Png)
    }
    finally {
        $tile.Dispose()
        $graphics.Dispose()
        $bitmap.Dispose()
    }
}

try {
    Write-Logo 'NoteBoardMark.png' 144 128 144 -Transparent
    Write-Logo 'StoreLogo.png' 50 50 50
    Write-Logo 'Square44x44Logo.png' 44 44 44
    Write-Logo 'Square150x150Logo.png' 150 150 125
    Write-Logo 'Wide310x150Logo.png' 310 150 125
    Write-Logo 'SplashScreen.png' 620 300 150
    foreach ($size in (16, 20, 24, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 256)) {
        $base = "Square44x44Logo.targetsize-$size"
        Write-Logo "$base.png" $size $size $size
        foreach ($variant in ('unplated', 'lightunplated')) {
            Copy-Item -LiteralPath (Join-Path $assets "$base.png") -Destination (Join-Path $assets "${base}_altform-$variant.png")
        }
    }
}
finally {
    $mark.Dispose()
}
