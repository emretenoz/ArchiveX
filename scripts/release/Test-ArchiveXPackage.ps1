<#
.SYNOPSIS
  Verifies an ArchiveX .msix: unpacks it, validates the manifest against the release policy and scans for files that must
  never ship. Exits 0 when valid, 1 otherwise.

.PARAMETER Path
  The .msix file.
.PARAMETER ExpectedVersion
  Four-part package version that the manifest must carry (default: from Directory.Build.props).
.PARAMETER ExpectedPublisher
  Publisher the manifest must carry (default: CN=ArchiveX Development).
.PARAMETER RequireSignature
  Also require a valid Authenticode signature (signtool verify /pa).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Path,
    [string]$ExpectedVersion,
    [string]$ExpectedPublisher,
    [switch]$RequireSignature
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) 'ArchiveX.Release.psm1') -Force

$work = $null
try {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Package not found: $Path" }
    $Path = (Resolve-Path -LiteralPath $Path).Path
    if ([System.IO.Path]::GetExtension($Path) -ne '.msix') { throw "Not an .msix file: $Path" }
    if (-not $ExpectedVersion) { $ExpectedVersion = (Get-ArchiveXVersionInfo).PackageVersion }
    if (-not $ExpectedPublisher) { $ExpectedPublisher = $DevelopmentPublisher }

    Write-Step "Verifying $Path"
    $work = Join-Path ([System.IO.Path]::GetTempPath()) ("ArchiveX.PackageCheck." + [guid]::NewGuid().ToString('N'))
    $makeappx = Find-SdkTool 'makeappx.exe'
    Invoke-Native -FilePath $makeappx -Arguments @('unpack', '/p', $Path, '/d', $work, '/o', '/nv') -What 'makeappx unpack' | Out-Null
    Write-Ok 'package unpacks (block map and content are consistent)'

    $problems = Test-ArchiveXManifestXml -ManifestPath (Join-Path $work 'AppxManifest.xml') -ExpectedVersion $ExpectedVersion `
        -ExpectedPublisher $ExpectedPublisher -PackageRoot $work
    foreach ($bad in (Test-ForbiddenPackageContent -PackageRoot $work)) { $problems.Add("Forbidden file in package: $bad") }
    # Phase 13.1: the decoder worker and its runtime configuration must ship next to ArchiveX.exe.
    foreach ($required in @('ArchiveX.exe', 'ArchiveX.dll', 'resources.pri', 'Microsoft.WindowsAppRuntime.dll', 'e_sqlite3.dll',
            'ArchiveX.MediaWorker.exe', 'ArchiveX.MediaWorker.dll', 'ArchiveX.MediaWorker.runtimeconfig.json',
            # Phase 17: the restricted plugin host and the SDK assembly it shares with plugins.
            'ArchiveX.PluginHost.exe', 'ArchiveX.PluginHost.dll', 'ArchiveX.PluginHost.runtimeconfig.json',
            'ArchiveX.Plugin.Abstractions.dll')) {
        if (-not (Test-Path -LiteralPath (Join-Path $work $required))) { $problems.Add("Required file missing: $required") }
    }

    # Check #2 (CHECK2-003): MSIX cannot declare a .NET runtime dependency, so the runtime must be inside the package and every
    # executable's runtimeconfig must name it as included (self-contained), never as a framework to be found on the machine.
    foreach ($runtimeFile in @('coreclr.dll', 'hostfxr.dll', 'hostpolicy.dll', 'System.Private.CoreLib.dll')) {
        if (-not (Test-Path -LiteralPath (Join-Path $work $runtimeFile))) { $problems.Add("The .NET runtime is not in the package: $runtimeFile missing") }
    }
    foreach ($config in @('ArchiveX.runtimeconfig.json', 'ArchiveX.MediaWorker.runtimeconfig.json', 'ArchiveX.PluginHost.runtimeconfig.json')) {
        $configPath = Join-Path $work $config
        if (-not (Test-Path -LiteralPath $configPath)) { $problems.Add("Required file missing: $config"); continue }
        $options = (Get-Content -LiteralPath $configPath -Raw | ConvertFrom-Json).runtimeOptions
        $names = @($options.PSObject.Properties.Name)
        if ($names -contains 'framework' -or $names -contains 'frameworks' -or $names -notcontains 'includedFrameworks') {
            $problems.Add("$config is framework-dependent; the package must be self-contained (CHECK2-003)")
        }
    }

    if ($RequireSignature) {
        $signtool = Find-SdkTool 'signtool.exe'
        & $signtool verify /pa /q $Path | Out-Null
        if ($LASTEXITCODE -ne 0) { $problems.Add('Authenticode signature is missing or not trusted on this machine (signtool verify /pa).') }
        else { Write-Ok 'signature valid and trusted' }
    }

    if ($problems.Count -gt 0) {
        Write-Host ''
        foreach ($p in $problems) { Write-Host "    FAIL $p" -ForegroundColor Red }
        throw ("{0} problem(s) found in {1}" -f $problems.Count, (Split-Path -Leaf $Path))
    }

    $files = (Get-ChildItem -LiteralPath $work -Recurse -File).Count
    Write-Ok ("manifest: ArchiveX {0}, x64, publisher '{1}', family {2}" -f $ExpectedVersion, $ExpectedPublisher,
        (Get-PackageFamilyName -Name 'ArchiveX' -Publisher $ExpectedPublisher))
    Write-Ok "capabilities within policy; write virtualization disabled; $files files; no forbidden content"
    Write-Host 'Package verification passed.' -ForegroundColor Green
    exit 0
}
catch {
    Write-Host ("ERROR: {0}" -f $_.Exception.Message) -ForegroundColor Red
    exit 1
}
finally {
    if ($work -and (Test-Path -LiteralPath $work)) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
}
