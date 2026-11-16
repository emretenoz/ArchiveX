<#
.SYNOPSIS
  Generates synthetic files for manually verifying previews (Phase 5). Never uses personal files.
.DESCRIPTION
  Creates <Root>\referenced (to register as a referenced folder) and <Root>\import (to import into the vault):
  images (JPEG, PNG with transparency, BMP, GIF, a large 6000x4000 PNG), a multi-page PDF, text/code in several
  encodings, a 40 MB log, a WAV tone, and corrupt / mislabelled / unsupported files.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\new-preview-samples.ps1 -Root $env:TEMP\ArchiveX.Phase5.Samples
#>
param([Parameter(Mandatory)] [string]$Root)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing

$ref = Join-Path $Root 'referenced'
$imp = Join-Path $Root 'import'
New-Item -ItemType Directory -Force $ref, $imp, (Join-Path $ref 'Belgeler') | Out-Null

function New-Picture([string]$Path, [int]$W, [int]$H, [System.Drawing.Imaging.ImageFormat]$Format, [string]$Label, [bool]$Alpha = $false) {
  $bmp = New-Object System.Drawing.Bitmap $W, $H, ([System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
  $g = [System.Drawing.Graphics]::FromImage($bmp)
  $g.SmoothingMode = 'AntiAlias'
  if ($Alpha) { $g.Clear([System.Drawing.Color]::Transparent) } else { $g.Clear([System.Drawing.Color]::FromArgb(255, 236, 244, 245)) }
  $brush = New-Object System.Drawing.Drawing2D.LinearGradientBrush((New-Object System.Drawing.Rectangle 0, 0, $W, $H), [System.Drawing.Color]::FromArgb(255, 14, 140, 150), [System.Drawing.Color]::FromArgb(255, 240, 167, 135), 45)
  $g.FillEllipse($brush, [int]($W * 0.1), [int]($H * 0.1), [int]($W * 0.8), [int]($H * 0.8))
  $g.FillRectangle([System.Drawing.Brushes]::Crimson, 0, 0, [int]($W / 8), [int]($H / 8))  # top-left marker
  $font = New-Object System.Drawing.Font 'Segoe UI', ([Math]::Max(8, $H / 14)), ([System.Drawing.FontStyle]::Bold)
  $g.DrawString($Label, $font, [System.Drawing.Brushes]::Black, [float]($W * 0.15), [float]($H * 0.42))
  $g.Dispose()
  $bmp.Save($Path, $Format)
  $bmp.Dispose()
}

New-Picture (Join-Path $ref 'Tatil İstanbul 2026.jpg') 1600 1067 ([System.Drawing.Imaging.ImageFormat]::Jpeg) 'JPEG 1600x1067'
New-Picture (Join-Path $ref 'logo-şeffaf.png') 512 512 ([System.Drawing.Imaging.ImageFormat]::Png) 'PNG alpha' $true
New-Picture (Join-Path $ref 'tarama.bmp') 640 480 ([System.Drawing.Imaging.ImageFormat]::Bmp) 'BMP'
New-Picture (Join-Path $ref 'ikon.gif') 256 256 ([System.Drawing.Imaging.ImageFormat]::Gif) 'GIF'
New-Picture (Join-Path $ref 'panorama-büyük.png') 6000 4000 ([System.Drawing.Imaging.ImageFormat]::Png) 'PNG 6000x4000 (downsampled)'
New-Picture (Join-Path $imp 'kasa-fotoğraf.jpg') 1200 1600 ([System.Drawing.Imaging.ImageFormat]::Jpeg) 'Vault JPEG'

# Misnamed: PNG content with a .txt name; text content with a .jpg name.
New-Picture (Join-Path $ref 'aslında-resim.txt') 300 200 ([System.Drawing.Imaging.ImageFormat]::Png) 'PNG named .txt'
[IO.File]::WriteAllText((Join-Path $ref 'aslında-metin.jpg'), "This is plain text named .jpg`r`n", (New-Object Text.UTF8Encoding $false))

# Corrupt / unsupported.
$rand = New-Object Random 42
$bytes = New-Object byte[] 40000; $rand.NextBytes($bytes); $bytes[0] = 0xFF; $bytes[1] = 0xD8; $bytes[2] = 0xFF; $bytes[3] = 0xE0
[IO.File]::WriteAllBytes((Join-Path $ref 'bozuk-fotoğraf.jpg'), $bytes)
$bytes = New-Object byte[] 5000; $rand.NextBytes($bytes)
[IO.File]::WriteAllBytes((Join-Path $ref 'bilinmeyen.bin'), $bytes)
$zipSrc = Join-Path $Root 'zip-src'; New-Item -ItemType Directory -Force $zipSrc | Out-Null
Set-Content (Join-Path $zipSrc 'a.txt') 'archive content'
Compress-Archive -Path (Join-Path $zipSrc '*') -DestinationPath (Join-Path $ref 'arşiv.zip') -Force
Remove-Item -Recurse -Force $zipSrc

# PDF (multi-page, text drawn with a standard font; no scripts or active content).
function New-Pdf([string]$Path, [int]$Pages, [string]$Title) {
  $objects = New-Object System.Collections.Generic.List[string]
  $kids = (0..($Pages - 1) | ForEach-Object { "$(4 + $_ * 2) 0 R" }) -join ' '
  $objects.Add('<< /Type /Catalog /Pages 2 0 R >>')
  $objects.Add("<< /Type /Pages /Kids [$kids] /Count $Pages >>")
  $objects.Add('<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>')
  for ($p = 1; $p -le $Pages; $p++) {
    $content = "0.05 0.55 0.59 rg 60 640 492 90 re f BT /F1 28 Tf 1 1 1 rg 80 675 Td ($Title) Tj ET BT /F1 18 Tf 0 0 0 rg 80 580 Td (Page $p of $Pages) Tj ET"
    $objects.Add("<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents $(5 + ($p - 1) * 2) 0 R >>")
    $objects.Add("<< /Length $($content.Length) >>`nstream`n$content`nendstream")
  }
  $sb = New-Object Text.StringBuilder
  [void]$sb.Append("%PDF-1.4`n")
  $offsets = @()
  for ($i = 0; $i -lt $objects.Count; $i++) { $offsets += $sb.Length; [void]$sb.Append("$($i + 1) 0 obj`n$($objects[$i])`nendobj`n") }
  $xref = $sb.Length
  [void]$sb.Append("xref`n0 $($objects.Count + 1)`n0000000000 65535 f`r`n")
  foreach ($o in $offsets) { [void]$sb.Append(('{0:D10} 00000 n' -f $o) + "`r`n") }
  [void]$sb.Append("trailer`n<< /Size $($objects.Count + 1) /Root 1 0 R >>`nstartxref`n$xref`n%%EOF`n")
  [IO.File]::WriteAllText($Path, $sb.ToString(), [Text.Encoding]::ASCII)
}
New-Pdf (Join-Path $ref 'Belgeler\Yıllık Rapor 2025.pdf') 12 'ArchiveX annual report'
New-Pdf (Join-Path $imp 'kasa-belge.pdf') 3 'Vault document'

# Text and code.
$utf8 = New-Object Text.UTF8Encoding $false
[IO.File]::WriteAllText((Join-Path $ref 'notlar.md'), "# Başlık`r`n`r`nŞubat ayı notları: **ılık** bir gün.`r`n`r`n> alıntı`r`n`r`n``````csharp`r`nvar x = 1;`r`n``````r`n`r`n<script>alert('not executed')</script>`r`n", $utf8)
[IO.File]::WriteAllText((Join-Path $ref 'Program.cs'), "using System;`r`n`r`n/* block`r`n   comment */`r`npublic static class Program`r`n{`r`n    // entry point`r`n    public static void Main() => Console.WriteLine(`"Merhaba dünya`");`r`n}`r`n", $utf8)
[IO.File]::WriteAllText((Join-Path $ref 'ayarlar.json'), "{`r`n  `"name`": `"ArchiveX`",`r`n  `"count`": 3,`r`n  `"enabled`": true`r`n}`r`n", $utf8)
[IO.File]::WriteAllText((Join-Path $ref 'utf16.txt'), "UTF-16 metni: İğüşöç`r`n", [Text.Encoding]::Unicode)
[IO.File]::WriteAllBytes((Join-Path $ref 'eski-kodlama.txt'), [Text.Encoding]::GetEncoding(1254).GetBytes("Windows-1254: Şubat ığdır`r`n"))
$log = Join-Path $ref 'büyük.log'
$line = $utf8.GetBytes("2026-11-16 09:00:00 INFO ArchiveX sentetik günlük satırı — ışık`r`n")
$fs = [IO.File]::Create($log)
try { for ($i = 0; $i -lt (40MB / $line.Length); $i++) { $fs.Write($line, 0, $line.Length) } } finally { $fs.Dispose() }

# Audio: 3 s 440 Hz stereo PCM WAV.
$rate = 44100; $ch = 2; $frames = $rate * 3; $data = $frames * $ch * 2
$ms = New-Object IO.MemoryStream; $w = New-Object IO.BinaryWriter $ms
$w.Write([Text.Encoding]::ASCII.GetBytes('RIFF')); $w.Write([int](36 + $data)); $w.Write([Text.Encoding]::ASCII.GetBytes('WAVEfmt '))
$w.Write([int]16); $w.Write([int16]1); $w.Write([int16]$ch); $w.Write([int]$rate); $w.Write([int]($rate * $ch * 2)); $w.Write([int16]($ch * 2)); $w.Write([int16]16)
$w.Write([Text.Encoding]::ASCII.GetBytes('data')); $w.Write([int]$data)
for ($f = 0; $f -lt $frames; $f++) { $v = [int16]([Math]::Sin(2 * [Math]::PI * 440 * $f / $rate) * 6000); $w.Write($v); $w.Write($v) }
$w.Flush(); [IO.File]::WriteAllBytes((Join-Path $ref 'ton.wav'), $ms.ToArray()); $w.Dispose()

Get-ChildItem -Recurse -File $Root | Select-Object @{n = 'File'; e = { $_.FullName.Substring($Root.Length + 1) } }, Length | Format-Table -AutoSize
