<#
.SYNOPSIS
  Phase 20 real-app walkthrough of the power tools through UI Automation (docs/PROGRESS.md, Phase 20).

.DESCRIPTION
  Seeds an isolated library below %TEMP%\ArchiveX.Tests (synthetic files only) with ArchiveX.CrashHelper `renameop ... walk`, which runs a
  bulk rename as a real job and is killed at its prepared step. Then starts the Debug build of ArchiveX with ARCHIVEX_DATA_DIR set and,
  using UI Automation patterns only (Invoke, Toggle, Value, SelectionItem; no mouse or keyboard input):
    1. checks that with power tools off there is no rename and no undo in the interface, and resumes the interrupted rename;
    2. switches power tools on in Settings;
    3. bulk-renames two JPEGs (their RAW file and sidecar join) through the rename dialog and the preview;
    4. undoes the rename and redoes it from the Operations page (each previewed and approved);
  and checks the files on disk after every step. Step results are printed as PASS/FAIL lines. Needs an unlocked desktop session.
  The script never touches anything outside the walk folder.
#>
param(
    [string]$WalkRoot = (Join-Path $env:TEMP 'ArchiveX.Tests\Phase20Walk'),
    [string]$AppExe = (Join-Path $PSScriptRoot '..\..\src\ArchiveX.App\bin\x64\Debug\net10.0-windows10.0.19041.0\win-x64\ArchiveX.exe'),
    [string]$Helper = (Join-Path $PSScriptRoot '..\..\tests\Helpers\ArchiveX.CrashHelper\bin\Debug\net10.0\ArchiveX.CrashHelper.exe'),
    [string]$Language = 'en'
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$testRoot = [IO.Path]::GetFullPath((Join-Path $env:TEMP 'ArchiveX.Tests')) + '\'
$WalkRoot = [IO.Path]::GetFullPath($WalkRoot)
if (-not $WalkRoot.StartsWith($testRoot, [StringComparison]::OrdinalIgnoreCase)) { throw "Root must be below $testRoot" }
$data = Join-Path $WalkRoot 'appdata'
$work = Join-Path $WalkRoot 'work'
$A = Join-Path $work 'A'
$results = [System.Collections.Generic.List[string]]::new()
function Check([string]$name, [bool]$ok, [string]$detail = '') { $line = ($(if ($ok) { 'PASS' } else { 'FAIL' })) + " $name $detail"; $results.Add($line); Write-Host $line }
function Names() { (Get-ChildItem -LiteralPath $A -Recurse -File | ForEach-Object { $_.FullName.Substring($A.Length + 1) } | Sort-Object) -join ';' }

$AE = [System.Windows.Automation.AutomationElement]
$TS = [System.Windows.Automation.TreeScope]
function Cond($prop, $value) { New-Object System.Windows.Automation.PropertyCondition($prop, $value) }
function Find($scope, $cond, [int]$tries = 20) { for ($i = 0; $i -lt $tries; $i++) { $e = $scope.FindFirst($TS::Descendants, $cond); if ($e) { return $e }; Start-Sleep -Milliseconds 300 }; return $null }
function ById($scope, $id, [int]$tries = 20) { Find $scope (Cond $AE::AutomationIdProperty $id) $tries }
function ByName($scope, $name, [int]$tries = 20) { Find $scope (Cond $AE::NameProperty $name) $tries }
function Invoke($e) { $e.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke(); Start-Sleep -Milliseconds 600 }
function Nav($win, $name) {
    $item = @($win.FindAll($TS::Descendants, (Cond $AE::ClassNameProperty 'Microsoft.UI.Xaml.Controls.NavigationViewItem')) | Where-Object { $_.Current.Name -eq $name })[0]
    if (-not $item) { throw "no navigation item $name" }
    $p = $null
    if ($item.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$p)) { $p.Select() } else { $item.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
    Start-Sleep -Milliseconds 1500
}
function Texts($e) { @($e.FindAll($TS::Descendants, (Cond $AE::ControlTypeProperty ([System.Windows.Automation.ControlType]::Text))) | ForEach-Object { $_.Current.Name }) }
function DialogOf($win) { $d = Find $win (Cond $AE::ClassNameProperty 'ContentDialog') 10; if ($d) { $d } else { $win } } # the dialog's popup, or the whole window
function Approve($win, [string]$startsWith) {
    $dialog = DialogOf $win
    if (-not $dialog) { throw 'no dialog' }
    $buttons = @($dialog.FindAll($TS::Descendants, (Cond $AE::ControlTypeProperty ([System.Windows.Automation.ControlType]::Button))))
    $b = $buttons | Where-Object { $_.Current.Name.StartsWith($startsWith) } | Select-Object -First 1
    if (-not $b) { throw "no button starting with $startsWith (have: $(($buttons | ForEach-Object { $_.Current.Name }) -join ' | '))" }
    $texts = Texts $dialog
    Invoke $b
    return ,$texts
}
function WaitFor([scriptblock]$cond, [int]$seconds = 30) { for ($i = 0; $i -lt $seconds * 4; $i++) { if (& $cond) { return $true }; Start-Sleep -Milliseconds 250 }; return $false }

# ------------------------------------------------------------------ seed (real kill of a rename job)
if (Test-Path $WalkRoot) { Remove-Item -LiteralPath $WalkRoot -Recurse -Force }
New-Item -ItemType Directory -Force $work | Out-Null
$start = New-Object System.Diagnostics.ProcessStartInfo $Helper
$start.Arguments = "renameop `"$data`" prepared `"$work`" walk" # Windows PowerShell 5.1: no ArgumentList
$start.RedirectStandardOutput = $true; $start.UseShellExecute = $false; $start.CreateNoWindow = $true
$start.StandardOutputEncoding = [Text.Encoding]::UTF8
$p = [System.Diagnostics.Process]::Start($start)
while (($line = $p.StandardOutput.ReadLine()) -ne $null) { if ($line -eq 'KILL-ME') { $p.Kill(); break } } # the helper starts no child process
$p.WaitForExit()
Check 'seed: rename job killed at prepared' ((Names) -match 'çekim 1\.jpg') (Names)

$env:ARCHIVEX_DATA_DIR = $data
$app = Start-Process -FilePath $AppExe -PassThru
try {
    $win = $null
    for ($i = 0; $i -lt 60 -and $null -eq $win; $i++) { Start-Sleep -Milliseconds 500; $win = $AE::RootElement.FindFirst($TS::Children, (Cond $AE::ProcessIdProperty $app.Id)) }
    if ($null -eq $win) { throw 'ArchiveX window did not appear' }
    Start-Sleep -Seconds 3

    # 1. power tools off: no rename, no undo; resume the interrupted rename
    Nav $win 'Operations'
    Check 'off: no undo button' ($null -eq (ById $win 'UndoOperationButton' 3))
    $resume = ByName $win 'Resume'
    Check 'interrupted rename offers Resume' ($null -ne $resume)
    Invoke $resume
    Check 'resume completed the rename' (WaitFor { (Names) -match 'Kapadokya 01\.jpg' -and (Names) -notmatch 'çekim' }) (Names)
    Nav $win 'All Files'
    Check 'off: no rename button' ($null -eq (ById $win 'BulkRenameButton' 3) -and $null -eq (ById $win 'RenameFileButton' 3))

    # 2. switch power tools on
    Nav $win 'Settings'
    $toggle = ById $win 'PowerToolsToggle'
    $tp = $toggle.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
    Check 'power tools off by default' ($tp.Current.ToggleState -eq 'Off')
    $tp.Toggle(); Start-Sleep -Seconds 1
    Check 'power tools switched on' ($tp.Current.ToggleState -eq 'On')
    Check 'settings file records it' ((Get-Content (Join-Path $data 'settings.json') -Raw) -match '"AdvancedFeaturesEnabled":\s*true')

    # 3. bulk rename of the two JPEGs in Kamera (the NEF and the sidecar join)
    Nav $win 'All Files'
    $rows = @($win.FindAll($TS::Descendants, (Cond $AE::ControlTypeProperty ([System.Windows.Automation.ControlType]::ListItem))) | Where-Object { $_.Current.Name -match '^DSC_004[23]\.jpg' })
    Check 'library lists the two JPEGs' ($rows.Count -eq 2) (($rows | ForEach-Object { $_.Current.Name }) -join ' | ')
    $rows[0].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $rows[1].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).AddToSelection()
    Start-Sleep -Seconds 1
    $bulk = ById $win 'BulkRenameButton'
    Check 'on: rename button shown for a selection' ($null -ne $bulk)
    Invoke $bulk
    $template = ById $win 'RenameTemplate'
    $template.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('Gezi {n:3}')
    Start-Sleep -Milliseconds 800
    $example = (ById $win 'RenameExample').Current.Name
    Check 'dialog shows an example' ($example -match 'Gezi 001') $example
    $template.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('Gezi {nope}')
    Start-Sleep -Milliseconds 800
    $validation = (ById $win 'RenameValidation').Current.Name
    Check 'dialog refuses an unknown token' ($validation -match 'Unknown token') $validation
    $template.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern).SetValue('Gezi {n:3}')
    Start-Sleep -Milliseconds 800
    [void](Approve $win 'Preview')
    Start-Sleep -Seconds 2
    $texts = Approve $win 'Rename 4'
    Check 'preview: related files join' (($texts -join ' ') -match '2 related file') ''
    Check 'preview: says it can be undone' (($texts -join ' ') -match 'can be undone on the Operations page')
    Check 'renamed on disk with related files' (WaitFor { (Names) -match 'Kamera\\Gezi 001\.NEF' -and (Names) -match 'Kamera\\Gezi 001\.jpg' -and (Names) -match 'Kamera\\Gezi 001\.xmp' -and (Names) -match 'Kamera\\Gezi 002\.jpg' }) (Names)

    # 4. undo and redo from the Operations page
    Nav $win 'Operations'
    $undo = ById $win 'UndoOperationButton'
    Check 'on: undo offered' ($null -ne $undo) $(if ($undo) { $undo.Current.Name })
    Invoke $undo
    Start-Sleep -Seconds 2
    $texts = Approve $win 'Undo for'
    Check 'undo restored the names' (WaitFor { (Names) -match 'Kamera\\DSC_0042\.NEF' -and (Names) -match 'Kamera\\dsc_0042\.xmp' -and (Names) -notmatch 'Gezi' }) (Names)
    Start-Sleep -Seconds 2
    Nav $win 'All Files'
    Nav $win 'Operations'
    $redo = @($win.FindAll($TS::Descendants, (Cond $AE::AutomationIdProperty 'UndoOperationButton')) | Where-Object { $_.Current.Name -like 'Redo*' })[0]
    Check 'redo offered on the undo' ($null -ne $redo)
    Invoke $redo
    Start-Sleep -Seconds 2
    [void](Approve $win 'Redo for')
    Check 'redo renamed again' (WaitFor { (Names) -match 'Kamera\\Gezi 001\.NEF' -and (Names) -match 'Kamera\\Gezi 002\.jpg' }) (Names)
    Start-Sleep -Seconds 2
    Nav $win 'All Files'
    Nav $win 'Operations'
    $states = (Texts $win) | Where-Object { $_ -in @('Undone', 'Redone', 'Can be undone while the files stay unchanged', 'Cannot be undone') }
    Check 'history states' ($states -contains 'Undone' -and $states -contains 'Redone') ($states -join ' | ')
}
finally {
    if (-not $app.HasExited) { [void]$app.CloseMainWindow(); if (-not $app.WaitForExit(20000)) { $app.Kill() } }
}
Check 'app closed normally' ($app.ExitCode -eq 0) "exit $($app.ExitCode)"
$results | Set-Content -Encoding utf8 (Join-Path $WalkRoot 'walk-results.txt')
if ($results | Where-Object { $_.StartsWith('FAIL') }) { exit 1 }
