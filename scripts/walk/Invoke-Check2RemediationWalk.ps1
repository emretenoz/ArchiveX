<#
.SYNOPSIS
  Check #2 remediation: real-app checks of the fixed findings through UI Automation (docs/audits/CHECK_2_REMEDIATION.md).

.DESCRIPTION
  Seeds an isolated library below %TEMP%\ArchiveX.Tests (synthetic files only) with ArchiveX.CrashHelper `fileops-walk seed` (it is
  killed at the prepared step of a move, so the app finds an interrupted operation), adds two same-named duplicates in similar folders,
  then starts the Debug build of ArchiveX with ARCHIVEX_DATA_DIR set and checks, using UI Automation patterns only (Invoke, Value,
  SelectionItem, Transform; no mouse or keyboard input) plus window captures (PrintWindow, the window is not brought to the front):
    CHECK2-001  ArchiveX Trash: removing a folder with its items lists them in Trash with their reason; Restore explains the removed folder.
    CHECK2-013  Delete tag: the dialog opens with keyboard focus on Cancel; Cancel keeps the tag; Delete removes it and focus stays in the page.
    CHECK2-027  Recovery and Operations row buttons name their row.
    CHECK2-014  Turkish: Roll back is "Geri sar", Undo stays "Geri al".
    CHECK2-016/037  Duplicates (en, tr) at 1320 px and 1000 px: captured for inspection; copy rows expose full, distinct paths.
  and runs the Axe.Windows scan on each visited page and dialog state. Results are PASS/FAIL lines; captures and scan results go to
  -OutDir. The script never touches anything outside the walk folder.
#>
param(
    [string]$WalkRoot = (Join-Path $env:TEMP 'ArchiveX.Tests\Check2Remediation'),
    [string]$AppExe = (Join-Path $PSScriptRoot '..\..\src\ArchiveX.App\bin\x64\Debug\net10.0-windows10.0.19041.0\win-x64\ArchiveX.exe'),
    [string]$Helper = (Join-Path $PSScriptRoot '..\..\tests\Helpers\ArchiveX.CrashHelper\bin\Debug\net10.0\ArchiveX.CrashHelper.exe'),
    [string]$Scanner = (Join-Path $PSScriptRoot '..\..\tools\ArchiveX.AccessibilityScan\bin\Debug\net10.0-windows\ArchiveX.AccessibilityScan.exe'),
    [string]$OutDir = (Join-Path $env:TEMP 'ArchiveX.Tests\Check2Remediation-out')
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type -TypeDefinition @'
using System; using System.Drawing; using System.Runtime.InteropServices;
public static class WinCapture {
  [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
  [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out RECT r);
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
  public static void Save(IntPtr hwnd, string path) {
    RECT r; GetWindowRect(hwnd, out r);
    using (var bmp = new Bitmap(r.Right - r.Left, r.Bottom - r.Top)) {
      using (var g = Graphics.FromImage(bmp)) { var hdc = g.GetHdc(); PrintWindow(hwnd, hdc, 2); g.ReleaseHdc(hdc); }
      bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
    }
  }
}
'@ -ReferencedAssemblies System.Drawing
$testRoot = [IO.Path]::GetFullPath((Join-Path $env:TEMP 'ArchiveX.Tests')) + '\'
$WalkRoot = [IO.Path]::GetFullPath($WalkRoot); $OutDir = [IO.Path]::GetFullPath($OutDir)
foreach ($r in $WalkRoot, $OutDir) { if (-not $r.StartsWith($testRoot, [StringComparison]::OrdinalIgnoreCase)) { throw "Root must be below $testRoot" } }
$data = Join-Path $WalkRoot 'appdata'; $work = Join-Path $WalkRoot 'work'; $A = Join-Path $work 'A'
$results = [System.Collections.Generic.List[string]]::new()
function Check([string]$name, [bool]$ok, [string]$detail = '') { $line = ($(if ($ok) { 'PASS' } else { 'FAIL' })) + " $name $detail"; $results.Add($line); Write-Host $line }
# Focus can only be judged while ArchiveX is the foreground app. If the system focus belongs to another process (the owner is using the
# desktop) or to nothing, the check is BLOCKED — neither a pass nor a product failure. No input is ever sent to bring ArchiveX forward.
function FocusCheck([string]$name, $app, [scriptblock]$ok) {
    $f = $AE::FocusedElement
    if ($null -eq $f -or $f.Current.ProcessId -ne $app.Id) {
        $line = "BLOCKED $name (ArchiveX is not the foreground app; focus: $(Focused))"; $results.Add($line); Write-Host $line; return
    }
    Check $name (& $ok (Focused)) (Focused)
}

$AE = [System.Windows.Automation.AutomationElement]; $TS = [System.Windows.Automation.TreeScope]; $CT = [System.Windows.Automation.ControlType]
function Cond($prop, $value) { New-Object System.Windows.Automation.PropertyCondition($prop, $value) }
function Find($scope, $cond, [int]$tries = 20) { for ($i = 0; $i -lt $tries; $i++) { $e = $scope.FindFirst($TS::Descendants, $cond); if ($e) { return $e }; Start-Sleep -Milliseconds 300 }; return $null }
function All($scope, $type) { @($scope.FindAll($TS::Descendants, (Cond $AE::ControlTypeProperty $type))) }
function ButtonStartingWith($scope, [string]$prefix, [int]$tries = 20) {
    for ($i = 0; $i -lt $tries; $i++) { $b = All $scope $CT::Button | Where-Object { $_.Current.Name.StartsWith($prefix) } | Select-Object -First 1; if ($b) { return $b }; Start-Sleep -Milliseconds 300 }
    throw "no button starting with '$prefix' (have: $((All $scope $CT::Button | ForEach-Object { $_.Current.Name }) -join ' | '))"
}
function Invoke($e) { $e.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep -Milliseconds 700 }
function Nav($win, $name) {
    $item = @($win.FindAll($TS::Descendants, (Cond $AE::ClassNameProperty 'Microsoft.UI.Xaml.Controls.NavigationViewItem')) | Where-Object { $_.Current.Name -eq $name })[0]
    if (-not $item) { throw "no navigation item $name" }
    $p = $null
    if ($item.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$p)) { $p.Select() } else { Invoke $item }
    Start-Sleep -Milliseconds 1800
}
function Dialog($win) { $d = Find $win (Cond $AE::ClassNameProperty 'ContentDialog') 15; if ($d) { $d } else { $win } } # the dialog's popup, or the whole window
function Focused() { $f = $AE::FocusedElement; if ($f) { "$($f.Current.ControlType.ProgrammaticName.Replace('ControlType.', '')) '$($f.Current.Name)' [$($f.Current.ClassName)#$($f.Current.AutomationId) pid $($f.Current.ProcessId)]" } else { '<none>' } }
function WaitFor([scriptblock]$cond, [int]$seconds = 30) { for ($i = 0; $i -lt $seconds * 4; $i++) { if (& $cond) { return $true }; Start-Sleep -Milliseconds 250 }; return $false }
function Capture($win, [string]$name) { $path = Join-Path $OutDir "$name.png"; [WinCapture]::Save([IntPtr]$win.Current.NativeWindowHandle, $path); Write-Host "    capture $path" }
function Resize($win, [int]$w, [int]$h) { $win.GetCurrentPattern([System.Windows.Automation.TransformPattern]::Pattern).Resize($w, $h); Start-Sleep -Milliseconds 1200 }
function Scan($app, [string]$label) {
    $out = & $Scanner --pid $app.Id --label $label --out $OutDir 2>&1
    Check "axe: $label" ($LASTEXITCODE -eq 0) (($out | Select-Object -First 4) -join ' / ')
}
function StartApp() {
    $env:ARCHIVEX_DATA_DIR = $data
    $app = Start-Process -FilePath $AppExe -PassThru
    $win = $null
    for ($i = 0; $i -lt 60 -and $null -eq $win; $i++) { Start-Sleep -Milliseconds 500; $win = $AE::RootElement.FindFirst($TS::Children, (Cond $AE::ProcessIdProperty $app.Id)) }
    if ($null -eq $win) { throw 'ArchiveX window did not appear' }
    Start-Sleep -Seconds 3
    Resize $win 1320 860
    return @($app, $win)
}
function StopApp($app) { if (-not $app.HasExited) { $app.CloseMainWindow() | Out-Null; if (-not $app.WaitForExit(15000)) { $app.Kill() } } }
function RunHelper([string]$arguments, [string]$killOn = $null) {
    $start = New-Object System.Diagnostics.ProcessStartInfo $Helper
    $start.Arguments = $arguments; $start.RedirectStandardOutput = $true; $start.UseShellExecute = $false; $start.CreateNoWindow = $true
    $start.StandardOutputEncoding = [Text.Encoding]::UTF8
    $p = [System.Diagnostics.Process]::Start($start)
    while (($line = $p.StandardOutput.ReadLine()) -ne $null) { if ($killOn -and $line -eq $killOn) { $p.Kill(); break } }
    $p.WaitForExit()
}

# ------------------------------------------------------------------ seed
if (Test-Path $WalkRoot) { Remove-Item -LiteralPath $WalkRoot -Recurse -Force }
if (Test-Path $OutDir) { Remove-Item -LiteralPath $OutDir -Recurse -Force }
New-Item -ItemType Directory -Force $work, $OutDir | Out-Null
# CHECK2-037: two same-named copies under a long, similar Turkish folder prefix (the seed scans and hashes folder A).
$prefix = Join-Path $A 'Arşiv 2024 Çalışma Belgeleri ve Uzun Klasör Adları\İş Müşteri Dosyaları Şubat'
foreach ($suffix in ' Ö', ' Ü') { $dir = Join-Path ($prefix + $suffix) 'Teklif'; New-Item -ItemType Directory -Force $dir | Out-Null; [IO.File]::WriteAllText((Join-Path $dir 'rapor.txt'), 'Check #2 walk: synthetic duplicate, safe to delete.') }
RunHelper "fileops-walk `"$data`" seed `"$work`"" 'KILL-ME'
Check 'seed: interrupted move left in place' (Test-Path (Join-Path $A 'ağaç.png'))

# ================================================================== English
$app, $win = StartApp
try {
    # ---------------------------------------------------------------- CHECK2-027 Recovery / Operations row names
    Nav $win 'Recovery'
    $resume = All $win $CT::Button | Where-Object { $_.Current.Name -like 'Resume: *' } | Select-Object -First 1
    Check 'CHECK2-027 Recovery Resume names its task' ($null -ne $resume) $(if ($resume) { "'$($resume.Current.Name)'" } else { ((All $win $CT::Button | ForEach-Object { $_.Current.Name }) -join ' | ') })
    Scan $app 'en-recovery'
    Nav $win 'Operations'
    $rb = All $win $CT::Button | Where-Object { $_.Current.Name -like 'Roll back: *' } | Select-Object -First 1
    Check 'CHECK2-027 Operations Roll back names its operation' ($null -ne $rb) $(if ($rb) { "'$($rb.Current.Name)'" })
    Scan $app 'en-operations'

    # ---------------------------------------------------------------- CHECK2-013 Delete tag
    Nav $win 'Tags'
    Invoke (ButtonStartingWith $win 'New tag')
    $d = Dialog $win
    $box = Find $d (Cond $AE::ControlTypeProperty $CT::Edit)
    $box.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('Check2 etiketi')
    Invoke (ButtonStartingWith $d 'Create')
    $row = @($win.FindAll($TS::Descendants, (Cond $AE::ControlTypeProperty $CT::ListItem)) | Where-Object { $_.Current.Name -like '*Check2 etiketi*' })[0]
    $row.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); Start-Sleep -Milliseconds 500
    Invoke (ButtonStartingWith $win 'Delete')
    $d = Dialog $win
    Start-Sleep -Milliseconds 600
    FocusCheck 'CHECK2-013 delete dialog opens with focus on Cancel' $app { param($f) $f -like "Button 'Cancel'*" }
    Scan $app 'en-tags-delete-dialog'
    Invoke (ButtonStartingWith $d 'Cancel')
    $still = Find $win (Cond $AE::NameProperty 'Check2 etiketi') 5
    Check 'CHECK2-013 Cancel keeps the tag' ($null -ne $still)
    FocusCheck 'CHECK2-013 focus returns after Cancel' $app { param($f) $f -ne '<none>' }
    $row = @($win.FindAll($TS::Descendants, (Cond $AE::ControlTypeProperty $CT::ListItem)) | Where-Object { $_.Current.Name -like '*Check2 etiketi*' })[0]
    $row.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); Start-Sleep -Milliseconds 500
    Invoke (ButtonStartingWith $win 'Delete')
    $d = Dialog $win
    Invoke (All $d $CT::Button | Where-Object { $_.Current.Name -eq 'Delete' } | Select-Object -First 1)
    Start-Sleep -Milliseconds 1200
    Check 'CHECK2-013 Delete removes the tag' ($null -eq (Find $win (Cond $AE::NameProperty 'Check2 etiketi') 3))
    FocusCheck 'CHECK2-013 focus is kept after the delete (on New tag when the list is empty)' $app { param($f) $f -like "Button 'New tag*" }

    # ---------------------------------------------------------------- CHECK2-037 Duplicates (en)
    Nav $win 'Duplicates'
    $marks = All $win $CT::CheckBox | Where-Object { $_.Current.Name -like '*rapor.txt' }
    $names = @($marks | ForEach-Object { $_.Current.Name })
    Check 'CHECK2-037 two rapor.txt copies with distinct full paths' (($names.Count -eq 2) -and ($names[0] -ne $names[1]) -and ($names -join '') -like '*Şubat Ö\Teklif\rapor.txt*') ($names -join ' | ')
    Capture $win 'en-duplicates-1320'
    Resize $win 1000 760; Capture $win 'en-duplicates-1000'; Resize $win 1320 860
    Scan $app 'en-duplicates'

    # ---------------------------------------------------------------- CHECK2-001 Trash
    Nav $win 'ArchiveX Trash'
    Check 'CHECK2-001 Trash page reachable and empty at first' ($null -ne (Find $win (Cond $AE::NameProperty 'ArchiveX Trash is empty') 10))
    Scan $app 'en-trash-empty'
    Nav $win 'Referenced Folders'
    $folderRows = @($win.FindAll($TS::Descendants, (Cond $AE::ControlTypeProperty $CT::ListItem)))
    Write-Host "    folder rows: $(($folderRows | ForEach-Object { $_.Current.Name }) -join ' | ')"
    $rowA = $folderRows | Where-Object { $_.Current.Name -eq 'A' -and $_.Current.ClassName -ne 'Microsoft.UI.Xaml.Controls.NavigationViewItem' } | Select-Object -First 1
    $rowA.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); Start-Sleep -Milliseconds 600
    Invoke (ButtonStartingWith $win 'Unregister the selected folder')
    $d = Dialog $win
    Write-Host "    dialog buttons: $(((All $d $CT::Button) | ForEach-Object { $_.Current.Name }) -join ' | ')"
    Invoke (ButtonStartingWith $d 'Remove and move to Trash')
    Start-Sleep -Seconds 4
    Nav $win 'ArchiveX Trash'
    $items = @($win.FindAll($TS::Descendants, (Cond $AE::ControlTypeProperty $CT::ListItem)) | Where-Object { $_.Current.Name -like '*folder was removed*' })
    Check 'CHECK2-001 removed folder items are listed in Trash with their reason' ($items.Count -ge 5) "$($items.Count) item(s); first: '$(if ($items) { $items[0].Current.Name })'"
    Capture $win 'en-trash-listed'
    Scan $app 'en-trash-listed'
    # Final re-audit §8a (Low): the actions follow the list in the tree (and so in Tab order). RA-01: Locate is offered for a removed folder.
    $list = Find $win (Cond $AE::NameProperty 'Items in ArchiveX Trash') 5
    $order = @($win.FindAll($TS::Descendants, [System.Windows.Automation.Condition]::TrueCondition) | ForEach-Object { $_.Current.Name })
    $iList = [Array]::IndexOf($order, 'Items in ArchiveX Trash'); $iRestore = [Array]::IndexOf($order, 'Restore selected items to the library')
    Check 'Trash Tab order: the list comes before Restore' (($iList -ge 0) -and ($iRestore -gt $iList)) "list $iList, restore $iRestore"
    $locate = Find $win (Cond $AE::NameProperty 'Locate the removed folder of the selected items at its new place') 5
    Check 'RA-01 Locate folder is disabled without a selection' (($null -ne $locate) -and -not $locate.Current.IsEnabled)
    if ($items.Count -gt 0) {
        $items[0].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); Start-Sleep -Milliseconds 500
        Check 'RA-01 Locate folder is enabled for an item of a removed folder' ($locate.Current.IsEnabled)
        Invoke (ButtonStartingWith $win 'Restore selected')
        $bar = (All $win $CT::Text | Where-Object { $_.Current.Name -like '*is back in Referenced Folders with its*' } | Select-Object -First 1)
        Check 'RA-01 restoring an item brings its removed folder back with all its items' ($null -ne $bar) $(if ($bar) { "'$($bar.Current.Name)'" })
        Check 'RA-01 no "add that folder again" dead-end message' ($null -eq (All $win $CT::Text | Where-Object { $_.Current.Name -like '*add that folder again*' } | Select-Object -First 1))
        FocusCheck 'CHECK2-001 focus stays in the page after Restore' $app { param($f) $f -ne '<none>' }
        Check 'RA-01 Trash is empty after the folder came back' ($null -ne (Find $win (Cond $AE::NameProperty 'ArchiveX Trash is empty') 10))
        Scan $app 'en-trash-restored'

        # RA-01, the re-audit's case: remove the folder again, rename it on disk, then Restore. The folder comes back as missing, to be located.
        Nav $win 'Referenced Folders'
        $rowA = @($win.FindAll($TS::Descendants, (Cond $AE::ControlTypeProperty $CT::ListItem))) | Where-Object { $_.Current.Name -eq 'A' -and $_.Current.ClassName -ne 'Microsoft.UI.Xaml.Controls.NavigationViewItem' } | Select-Object -First 1
        Check 'RA-01 the restored folder is listed in Referenced Folders' ($null -ne $rowA)
        $rowA.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); Start-Sleep -Milliseconds 600
        Invoke (ButtonStartingWith $win 'Unregister the selected folder')
        Invoke (ButtonStartingWith (Dialog $win) 'Remove and move to Trash')
        Start-Sleep -Seconds 4
        Rename-Item -LiteralPath $A -NewName 'A yeni'
        Nav $win 'ArchiveX Trash'
        $items = @($win.FindAll($TS::Descendants, (Cond $AE::ControlTypeProperty $CT::ListItem)) | Where-Object { $_.Current.Name -like '*folder was removed*' })
        $items[0].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select(); Start-Sleep -Milliseconds 500
        Invoke (ButtonStartingWith $win 'Restore selected')
        $bar = (All $win $CT::Text | Where-Object { $_.Current.Name -like '*not at that place now*' } | Select-Object -First 1)
        Check 'RA-01 a renamed removed folder comes back as missing and the message says to locate it' ($null -ne $bar) $(if ($bar) { "'$($bar.Current.Name)'" })
        Capture $win 'en-trash-restored-renamed'
        Rename-Item -LiteralPath (Join-Path $work 'A yeni') -NewName 'A'
    }
}
finally { StopApp $app }

# ================================================================== Turkish
RunHelper "fileops-walk `"$data`" lang-tr `"$work`""
$app, $win = StartApp
try {
    Nav $win 'İşlemler'
    $rbTr = All $win $CT::Button | Where-Object { $_.Current.Name -like 'Geri sar: *' } | Select-Object -First 1
    $undoTr = All $win $CT::Button | Where-Object { $_.Current.Name -like 'Geri al*' } | Select-Object -First 1
    Check 'CHECK2-014 Turkish roll back is "Geri sar"' ($null -ne $rbTr) $(if ($rbTr) { "'$($rbTr.Current.Name)'" })
    Check 'CHECK2-014 no roll-back button is called "Geri al"' ($null -eq $undoTr -or $undoTr.Current.Name -notlike 'Geri al:*') $(if ($undoTr) { "'$($undoTr.Current.Name)'" })
    Capture $win 'tr-operations-1320'
    Scan $app 'tr-operations'
    Nav $win 'Yinelenenler'
    $off = All $win $CT::Text | Where-Object { $_.Current.Name -like 'Kapalı:*' } | Select-Object -First 1
    Check 'CHECK2-016 Turkish switch text says "Analiz et"' ($off -and $off.Current.Name -like "*Analiz et*") $(if ($off) { "'$($off.Current.Name)'" })
    Capture $win 'tr-duplicates-1320'
    Resize $win 1000 760; Capture $win 'tr-duplicates-1000'
    Resize $win 820 700; Capture $win 'tr-duplicates-820'; Resize $win 1320 860
    Scan $app 'tr-duplicates'
    Nav $win 'ArchiveX Çöp Kutusu'
    Capture $win 'tr-trash'
    Scan $app 'tr-trash'
}
finally { StopApp $app }

Check 'app left no worker process' (-not (Get-Process -Name 'ArchiveX.MediaWorker', 'ArchiveX.PluginHost' -ErrorAction SilentlyContinue))
$results | Set-Content -LiteralPath (Join-Path $OutDir 'results.txt') -Encoding UTF8
Write-Host ''
Write-Host ("{0} passed, {1} failed, {2} blocked. Output: {3}" -f @($results | Where-Object { $_ -like 'PASS*' }).Count, @($results | Where-Object { $_ -like 'FAIL*' }).Count, @($results | Where-Object { $_ -like 'BLOCKED*' }).Count, $OutDir)
