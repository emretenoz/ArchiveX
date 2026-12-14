<#
.SYNOPSIS
  Keyboard walk: presses Tab through every ArchiveX page and records each focus stop (Check #2 final re-audit §8a, round 4).

.DESCRIPTION
  Starts a development build with an isolated data folder (below %TEMP%\ArchiveX.Tests, synthetic data only), opens each sidebar
  destination through UI Automation, then sends real Tab key presses — ONLY while ArchiveX is the foreground window; if anything else
  comes to the front the walk stops at once and reports BLOCKED. For each page it checks that the Tab cycle closes, every stop has a
  name, and focus never leaves ArchiveX. On ArchiveX Trash it removes the first registered folder with its items first (through the UI), selects a row
  with the arrow keys and checks that the next Tab stop is Restore. No Windows setting is changed.
.EXAMPLE
  powershell -ExecutionPolicy Bypass -File scripts\walk\Invoke-TabWalk.ps1 -DataDir $env:TEMP\ArchiveX.Tests\TabWalk\data
#>
param(
    [Parameter(Mandatory = $true)][string]$DataDir,
    [string]$AppExe,
    [string]$Out = (Join-Path $env:TEMP 'ArchiveX.Tests\TabWalk-out'),
    [int]$MaxStops = 80,
    [switch]$TrashOnly
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
if (-not $AppExe) { $AppExe = Join-Path $root '..\src\ArchiveX.App\bin\x64\Debug\net10.0-windows10.0.19041.0\win-x64\ArchiveX.exe' }
$testRoot = [IO.Path]::GetFullPath((Join-Path $env:TEMP 'ArchiveX.Tests')) + '\'
foreach ($r in $DataDir, $Out) { if (-not ([IO.Path]::GetFullPath($r)).StartsWith($testRoot, [StringComparison]::OrdinalIgnoreCase)) { throw "Must be below $testRoot" } }
New-Item -ItemType Directory -Force $Out | Out-Null
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type -TypeDefinition @'
using System; using System.Runtime.InteropServices;
public static class Keys {
  [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
  public static uint ForegroundPid() { uint p; GetWindowThreadProcessId(GetForegroundWindow(), out p); return p; }
  public static void Press(byte vk) { keybd_event(vk, 0, 0, UIntPtr.Zero); keybd_event(vk, 0, 2, UIntPtr.Zero); }
}
'@
$AE = [System.Windows.Automation.AutomationElement]; $TS = [System.Windows.Automation.TreeScope]; $CT = [System.Windows.Automation.ControlType]
function Cond($p, $v) { New-Object System.Windows.Automation.PropertyCondition($p, $v) }
$results = [System.Collections.Generic.List[string]]::new()
$log = [System.Collections.Generic.List[string]]::new()
function Check([string]$name, [bool]$ok, [string]$detail = '') { $l = ($(if ($ok) { 'PASS' } else { 'FAIL' })) + " $name $detail"; $results.Add($l); Write-Host $l }
class BlockedException : Exception { BlockedException([string]$m) : base($m) {} }
function Key([byte]$vk) {
    if ([Keys]::ForegroundPid() -ne $script:app.Id) { throw [BlockedException]::new('ArchiveX is not the foreground window; no key was sent') }
    [Keys]::Press($vk); Start-Sleep -Milliseconds 220
}
function Stop() { $f = $AE::FocusedElement; if ($f) { [pscustomobject]@{ Pid = $f.Current.ProcessId; Type = $f.Current.ControlType.ProgrammaticName.Replace('ControlType.', ''); Name = $f.Current.Name; Id = "$($f.Current.ClassName)#$($f.Current.AutomationId)#$($f.Current.Name)"; El = $f } } }
function Nav($name) {
    $item = @($script:win.FindAll($TS::Descendants, (Cond $AE::ClassNameProperty 'Microsoft.UI.Xaml.Controls.NavigationViewItem')) | Where-Object { $_.Current.Name -eq $name })[0]
    if ($null -eq $item) { throw "no navigation item '$name'" }
    $p = $null; if ($item.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$p)) { $p.Select() } else { $item.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
    Start-Sleep -Milliseconds 1800
}

$env:ARCHIVEX_DATA_DIR = $DataDir
$script:app = Start-Process -FilePath $AppExe -PassThru
$script:win = $null
for ($i = 0; $i -lt 60 -and $null -eq $script:win; $i++) { Start-Sleep -Milliseconds 500; $script:win = $AE::RootElement.FindFirst($TS::Children, (Cond $AE::ProcessIdProperty $script:app.Id)) }
Start-Sleep -Seconds 3
$script:win.GetCurrentPattern([System.Windows.Automation.TransformPattern]::Pattern).Resize(1320, 860); Start-Sleep -Milliseconds 800
try {
    $pages = @($script:win.FindAll($TS::Descendants, (Cond $AE::ClassNameProperty 'Microsoft.UI.Xaml.Controls.NavigationViewItem')) | ForEach-Object { $_.Current.Name } | Where-Object { $_ })
    foreach ($page in $(if ($TrashOnly) { @() } else { $pages })) {
        Nav $page
        $stops = [System.Collections.Generic.List[object]]::new(); $closed = $false; $left = $false
        for ($n = 0; $n -lt $MaxStops; $n++) {
            Key 0x09
            $s = Stop
            if ($null -eq $s -or $s.Pid -ne $script:app.Id) { $left = $true; break }
            if ($stops.Count -gt 0 -and $s.Id -eq $stops[0].Id) { $closed = $true; break }
            $stops.Add($s)
        }
        $unnamed = @($stops | Where-Object { [string]::IsNullOrWhiteSpace($_.Name) }).Count
        $log.Add("=== $page ($($stops.Count) stops)"); foreach ($s in $stops) { $log.Add("   $($s.Type) `"$($s.Name)`"") }
        Check "tab walk: $page" ($closed -and -not $left -and $unnamed -eq 0) "($($stops.Count) stops, unnamed $unnamed, cycle closed $closed, left window $left)"
    }

    # Trash keyboard flow (§8a Low, fixed in round 4): select a row with the keyboard, then one Tab reaches Restore.
    $folders = @($pages | Where-Object { $_ -in 'Referenced Folders', 'Başvurulan Klasörler' })[0]
    Nav $folders
    function Wait-Element([scriptblock]$find, [string]$what) { for ($i = 0; $i -lt 30; $i++) { $e = & $find; if ($e) { return $e }; Start-Sleep -Milliseconds 300 }; throw "set-up: $what not found (buttons: $((@($script:win.FindAll($TS::Descendants, (Cond $AE::ControlTypeProperty $CT::Button))) | ForEach-Object { $_.Current.Name }) -join ' | '))" }
    $rowA = Wait-Element { @($script:win.FindAll($TS::Descendants, (Cond $AE::ControlTypeProperty $CT::ListItem))) | Where-Object { $_.Current.ClassName -eq 'ListViewItem' } | Select-Object -First 1 } 'a registered folder row'
    Write-Host "    set-up: removing folder '$($rowA.Current.Name)' with its items"
    $rowA.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); Start-Sleep -Milliseconds 600
    $b = Wait-Element { @($script:win.FindAll($TS::Descendants, (Cond $AE::ControlTypeProperty $CT::Button))) | Where-Object { $_.Current.IsEnabled -and ($_.Current.Name -like 'Unregister the selected folder*' -or $_.Current.Name -like 'Seçili klasörün kaydını*') } | Select-Object -First 1 } 'the enabled Unregister button'
    $b.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep -Milliseconds 900
    # The dialog's buttons live in a popup; search the whole window (as the remediation walk does).
    $go = Wait-Element { @($script:win.FindAll($TS::Descendants, (Cond $AE::ControlTypeProperty $CT::Button))) | Where-Object { $_.Current.Name -like 'Remove and move to Trash*' -or $_.Current.Name -like 'Kaldır ve Çöp Kutusu*' } | Select-Object -First 1 } 'the "Remove and move to Trash" button'
    $go.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep -Seconds 4
    Nav (@($pages | Where-Object { $_ -like 'ArchiveX Trash' -or $_ -like 'ArchiveX Çöp Kutusu' })[0])
    $first = @($script:win.FindAll($TS::Descendants, (Cond $AE::ControlTypeProperty $CT::ListItem))) | Where-Object { $_.Current.ClassName -eq 'ListViewItem' } | Select-Object -First 1
    Check 'Trash has rows for the keyboard check' ($null -ne $first)
    if ($first) {
        $first.SetFocus(); Start-Sleep -Milliseconds 400
        Key 0x20                       # Space selects the focused row
        Key 0x09                       # one Tab
        $s = Stop
        Check 'Trash: from a selected row, the next Tab stop is Restore' ($s.Name -like 'Restore selected items*') "($($s.Type) '$($s.Name)')"
        Check 'Trash: Restore is enabled for the keyboard selection' ($s.El.Current.IsEnabled)
        Key 0x09
        $s2 = Stop
        Check 'Trash: the next stop is Locate folder' ($s2.Name -like 'Locate the removed folder*') "($($s2.Type) '$($s2.Name)')"
        # Locate opens the system folder picker; it is not pressed here (covered by tests and the UI Automation walk).
    }
}
catch [BlockedException] { $results.Add("BLOCKED $($_.Exception.Message)"); Write-Host "BLOCKED $($_.Exception.Message)" }
catch { $results.Add("FAIL walk error: $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))"); Write-Host "FAIL walk error: $($_.Exception.Message) (line $($_.InvocationInfo.ScriptLineNumber))" }
finally {
    if (-not $script:app.HasExited) { $script:app.CloseMainWindow() | Out-Null; if (-not $script:app.WaitForExit(15000)) { $script:app.Kill() } }
}
$log | Set-Content -LiteralPath (Join-Path $Out 'tab-walk.txt') -Encoding UTF8
$results | Set-Content -LiteralPath (Join-Path $Out 'results.txt') -Encoding UTF8
Write-Host ("{0} passed, {1} failed, {2} blocked. Output: {3}" -f @($results | Where-Object { $_ -like 'PASS*' }).Count, @($results | Where-Object { $_ -like 'FAIL*' }).Count, @($results | Where-Object { $_ -like 'BLOCKED*' }).Count, $Out)
