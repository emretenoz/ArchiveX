<#
.SYNOPSIS
  Phase 18: runs the Axe.Windows accessibility rules on every ArchiveX page (docs/ACCESSIBILITY.md).

.DESCRIPTION
  Starts a development build of ArchiveX with an isolated data folder, opens every sidebar destination through UI Automation
  (no keyboard or mouse input, nothing is clicked), scans the window with tools\ArchiveX.AccessibilityScan after each page and
  closes the app. Needs an interactive, unlocked desktop session; CI does not run it.

  The data folder must be below %TEMP%\ArchiveX.Tests (synthetic data only). Seed one first, for example:
    tests\Helpers\ArchiveX.CrashHelper\bin\Debug\net10.0\ArchiveX.CrashHelper.exe seed-walk <data folder> <folder of synthetic files>

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\accessibility\Invoke-ArchiveXAccessibilityScan.ps1 -DataDir $env:TEMP\ArchiveX.Tests\Scan\A
#>
param(
    [Parameter(Mandatory = $true)][string]$DataDir,
    [string]$AppExe,
    [string]$ScanExe,
    [string]$Out = (Join-Path $env:TEMP 'ArchiveX.Tests\AccessibilityScan')
)
$ErrorActionPreference = 'Stop'
# Defaults are computed here: Windows PowerShell 5.1 can leave $PSScriptRoot empty inside the param block (seen with -File, Check #2).
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $AppExe) { $AppExe = Join-Path $here '..\..\src\ArchiveX.App\bin\x64\Debug\net10.0-windows10.0.19041.0\win-x64\ArchiveX.exe' }
if (-not $ScanExe) { $ScanExe = Join-Path $here '..\..\tools\ArchiveX.AccessibilityScan\bin\Debug\net10.0-windows\ArchiveX.AccessibilityScan.exe' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

$testRoot = [IO.Path]::GetFullPath((Join-Path $env:TEMP 'ArchiveX.Tests')) + '\'
$DataDir = [IO.Path]::GetFullPath($DataDir)
if (-not $DataDir.StartsWith($testRoot, [StringComparison]::OrdinalIgnoreCase)) { throw "DataDir must be below $testRoot (synthetic data only)" }
foreach ($f in @($AppExe, $ScanExe)) { if (-not (Test-Path $f)) { throw "Not built: $f (dotnet build ArchiveX.sln; dotnet build tools\ArchiveX.AccessibilityScan)" } }
if (Get-Process ArchiveX -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq [IO.Path]::GetFullPath($AppExe) }) { throw 'This ArchiveX build is already running; close it first.' }

$AE = [System.Windows.Automation.AutomationElement]
$TS = [System.Windows.Automation.TreeScope]
New-Item -ItemType Directory -Force $Out | Out-Null

$env:ARCHIVEX_DATA_DIR = $DataDir
$app = Start-Process -FilePath $AppExe -PassThru
try {
    $root = $null
    for ($i = 0; $i -lt 60 -and $null -eq $root; $i++) {
        Start-Sleep -Milliseconds 500
        $root = $AE::RootElement.FindFirst($TS::Children, (New-Object System.Windows.Automation.PropertyCondition($AE::ProcessIdProperty, $app.Id)))
    }
    if ($null -eq $root) { throw 'ArchiveX window did not appear' }

    $navCondition = New-Object System.Windows.Automation.PropertyCondition($AE::ClassNameProperty, 'Microsoft.UI.Xaml.Controls.NavigationViewItem')
    $items = $null
    for ($i = 0; $i -lt 30; $i++) { $items = $root.FindAll($TS::Descendants, $navCondition); if ($items.Count -ge 10) { break }; Start-Sleep -Milliseconds 500 }
    $names = @($items | ForEach-Object { $_.Current.Name })
    Write-Host "Pages: $($names.Count)"

    $failed = 0
    foreach ($name in $names) {
        $item = @($root.FindAll($TS::Descendants, $navCondition) | Where-Object { $_.Current.Name -eq $name })[0]
        $pattern = $null
        if ($item.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$pattern)) { $pattern.Select() }
        elseif ($item.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$pattern)) { $pattern.Invoke() }
        Start-Sleep -Milliseconds 1500
        & $ScanExe --pid $app.Id --label $name --out $Out
        if ($LASTEXITCODE -ne 0) { $failed++ }
    }

    Write-Host "Results: $(Join-Path $Out 'scan-results.jsonl') ($failed page(s) with errors)"
}
finally {
    if (-not $app.HasExited) { [void]$app.CloseMainWindow(); if (-not $app.WaitForExit(15000)) { $app.Kill() } }
}
if ($failed -gt 0) { exit 1 }
