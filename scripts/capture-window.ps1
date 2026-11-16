<#
.SYNOPSIS
  Launches ArchiveX with an isolated data directory and saves a screenshot of its window.
  Used for manual/visual smoke checks; it never touches the real %LOCALAPPDATA%\ArchiveX.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\capture-window.ps1 -Output shot.png
#>
param(
  [string]$Exe = "$PSScriptRoot\..\src\ArchiveX.App\bin\x64\Debug\net10.0-windows10.0.19041.0\win-x64\ArchiveX.exe",
  [string]$DataDir = (Join-Path ([IO.Path]::GetTempPath()) "ArchiveX.Smoke"),
  [string]$Output = (Join-Path ([IO.Path]::GetTempPath()) "archivex-window.png"),
  [int]$WaitSeconds = 6,
  [switch]$KeepRunning
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type @'
using System;
using System.Runtime.InteropServices;
public static class ArchiveXWin32 {
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
}
'@
[ArchiveXWin32]::SetProcessDPIAware() | Out-Null

$env:ARCHIVEX_DATA_DIR = $DataDir
$p = Start-Process -FilePath (Resolve-Path $Exe) -PassThru
Start-Sleep -Seconds $WaitSeconds
$p.Refresh()
if ($p.HasExited) { throw "ArchiveX exited early with code $($p.ExitCode)" }

[ArchiveXWin32]::SetForegroundWindow($p.MainWindowHandle) | Out-Null
Start-Sleep -Milliseconds 700
$r = New-Object ArchiveXWin32+RECT
[ArchiveXWin32]::GetWindowRect($p.MainWindowHandle, [ref]$r) | Out-Null
$w = $r.Right - $r.Left; $h = $r.Bottom - $r.Top
$bmp = New-Object System.Drawing.Bitmap $w, $h
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($r.Left, $r.Top, 0, 0, $bmp.Size)
$bmp.Save($Output, [System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose(); $bmp.Dispose()
"Saved $Output ($w x $h); PID $($p.Id)"
if (-not $KeepRunning) { Stop-Process -Id $p.Id -Confirm:$false }
