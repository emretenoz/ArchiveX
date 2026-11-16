<#
.SYNOPSIS
  Regenerates ArchiveX's provisional brand assets (MSIX logos, splash screen, application icon).

.DESCRIPTION
  PROVISIONAL BRANDING. The artwork is a simple archive box drawn with System.Drawing on the existing teal accent
  (#0E8C96, see src/ArchiveX.App/Styles/Theme.xaml). It is not final artwork. No fonts, no third-party images.
  Output is deterministic for a given Windows GDI+ version; the generated files are committed so builds never
  depend on this script.

.PARAMETER Output
  Target folder. Default: src/ArchiveX.App/Assets.
#>
[CmdletBinding()]
param(
    [string]$Output
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$Teal = [System.Drawing.Color]::FromArgb(255, 0x0E, 0x8C, 0x96)
$TealDark = [System.Drawing.Color]::FromArgb(255, 0x0B, 0x74, 0x7D)
$White = [System.Drawing.Color]::White

function New-RoundedPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    if ($r -le 0) { $p.AddRectangle((New-Object System.Drawing.RectangleF($x, $y, $w, $h))); return $p }
    $d = 2 * $r
    $p.AddArc($x, $y, $d, $d, 180, 90)
    $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
    $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
    $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
    $p.CloseFigure()
    return $p
}

# Draws the archive box glyph centred in a square of side $s at ($ox,$oy).
function Draw-Glyph($g, [float]$ox, [float]$oy, [float]$s, $color) {
    $brush = New-Object System.Drawing.SolidBrush($color)
    $lidH = $s * 0.20
    $lid = New-RoundedPath ($ox + $s * 0.08) ($oy + $s * 0.14) ($s * 0.84) $lidH ($s * 0.05)
    $g.FillPath($brush, $lid)
    $body = New-RoundedPath ($ox + $s * 0.14) ($oy + $s * 0.38) ($s * 0.72) ($s * 0.50) ($s * 0.06)
    $g.FillPath($brush, $body)
    # Label slot cut out of the body (drawn in the background colour by the caller via $slotColor).
    $brush.Dispose(); $lid.Dispose(); $body.Dispose()
}

function Draw-Slot($g, [float]$ox, [float]$oy, [float]$s, $color) {
    $brush = New-Object System.Drawing.SolidBrush($color)
    $slot = New-RoundedPath ($ox + $s * 0.36) ($oy + $s * 0.48) ($s * 0.28) ($s * 0.09) ($s * 0.045)
    $g.FillPath($brush, $slot)
    $brush.Dispose(); $slot.Dispose()
}

function New-Canvas([int]$w, [int]$h) {
    $bmp = New-Object System.Drawing.Bitmap($w, $h, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.PixelOffsetMode = [System.Drawing.Drawing2D.PixelOffsetMode]::HighQuality
    $g.Clear([System.Drawing.Color]::Transparent)
    return @($bmp, $g)
}

# Icon tile: teal rounded square with a white glyph; transparent corners work on light and dark surfaces.
function New-IconBitmap([int]$size, [double]$padding) {
    $bmp, $g = New-Canvas $size $size
    $inset = [float]($size * $padding)
    $tile = [float]($size - 2 * $inset)
    $bg = New-Object System.Drawing.SolidBrush($Teal)
    $path = New-RoundedPath $inset $inset $tile $tile ([float]($tile * 0.18))
    $g.FillPath($bg, $path)
    $gs = $tile * 0.72
    $go = $inset + ($tile - $gs) / 2
    Draw-Glyph $g $go $go $gs $White
    Draw-Slot $g $go $go $gs $Teal
    $bg.Dispose(); $path.Dispose(); $g.Dispose()
    return $bmp
}

# Tile/splash: glyph only on a transparent background; the manifest supplies the teal background colour.
function New-GlyphBitmap([int]$w, [int]$h, [double]$glyphFraction) {
    $bmp, $g = New-Canvas $w $h
    $gs = [float]([Math]::Min($w, $h) * $glyphFraction)
    Draw-Glyph $g (($w - $gs) / 2) (($h - $gs) / 2) $gs $White
    Draw-Slot $g (($w - $gs) / 2) (($h - $gs) / 2) $gs $TealDark
    $g.Dispose()
    return $bmp
}

function Save-Png($bmp, [string]$name) {
    $path = Join-Path $Output $name
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    Write-Host "  $name"
}

if (-not $Output) { $Output = Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) '..\src\ArchiveX.App\Assets' }
New-Item -ItemType Directory -Force -Path $Output | Out-Null
$Output = (Resolve-Path $Output).Path
Write-Host "Writing provisional brand assets to $Output"

$scales = @{ 100 = 1.0; 125 = 1.25; 150 = 1.5; 200 = 2.0; 400 = 4.0 }
foreach ($scale in ($scales.Keys | Sort-Object)) {
    $f = $scales[$scale]
    Save-Png (New-IconBitmap ([int][Math]::Round(44 * $f)) 0.04) "Square44x44Logo.scale-$scale.png"
    Save-Png (New-GlyphBitmap ([int][Math]::Round(150 * $f)) ([int][Math]::Round(150 * $f)) 0.50) "Square150x150Logo.scale-$scale.png"
    Save-Png (New-GlyphBitmap ([int][Math]::Round(310 * $f)) ([int][Math]::Round(150 * $f)) 0.50) "Wide310x150Logo.scale-$scale.png"
    Save-Png (New-IconBitmap ([int][Math]::Round(50 * $f)) 0.0) "StoreLogo.scale-$scale.png"
    Save-Png (New-GlyphBitmap ([int][Math]::Round(620 * $f)) ([int][Math]::Round(300 * $f)) 0.45) "SplashScreen.scale-$scale.png"
}

# Taskbar / Start / Explorer sizes. Plated and unplated variants use the same self-contained tile.
$targetSizes = 16, 20, 24, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 256
foreach ($t in $targetSizes) {
    Save-Png (New-IconBitmap $t 0.0) "Square44x44Logo.targetsize-$t.png"
    Save-Png (New-IconBitmap $t 0.0) "Square44x44Logo.targetsize-${t}_altform-unplated.png"
    Save-Png (New-IconBitmap $t 0.0) "Square44x44Logo.targetsize-${t}_altform-lightunplated.png"
}

# Multi-resolution .ico (PNG-compressed entries) for the executable and the window.
$icoSizes = 16, 20, 24, 32, 40, 48, 64, 256
$frames = foreach ($s in $icoSizes) {
    $bmp = New-IconBitmap $s 0.0
    $ms = New-Object System.IO.MemoryStream
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    , @($s, $ms.ToArray())
}
$icoPath = Join-Path $Output 'ArchiveX.ico'
$fs = [System.IO.File]::Create($icoPath)
try {
    $w = New-Object System.IO.BinaryWriter($fs)
    $w.Write([UInt16]0); $w.Write([UInt16]1); $w.Write([UInt16]$frames.Count)
    $offset = 6 + 16 * $frames.Count
    foreach ($fr in $frames) {
        $s = $fr[0]; $bytes = $fr[1]
        $dim = if ($s -ge 256) { 0 } else { $s }
        $w.Write([byte]$dim); $w.Write([byte]$dim); $w.Write([byte]0); $w.Write([byte]0)
        $w.Write([UInt16]1); $w.Write([UInt16]32); $w.Write([UInt32]$bytes.Length); $w.Write([UInt32]$offset)
        $offset += $bytes.Length
    }
    foreach ($fr in $frames) { $w.Write([byte[]]$fr[1]) }
    $w.Flush()
}
finally { $fs.Dispose() }
Write-Host "  ArchiveX.ico"
Write-Host 'Done (provisional branding).'
