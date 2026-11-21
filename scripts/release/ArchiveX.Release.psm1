# Shared helpers for the ArchiveX release scripts. Works in Windows PowerShell 5.1 and PowerShell 7.
# Rules: every failure throws (callers exit nonzero); native tools are checked through Invoke-Native; paths are always
# quoted/passed as arguments (spaces are fine); no credentials are read except through explicit parameters/env vars.

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path

# Capabilities the ArchiveX package may declare (least privilege; see docs/PACKAGING.md). Anything else fails verification.
$script:AllowedCapabilities = @('runFullTrust', 'unvirtualizedResources')
$script:DevelopmentPublisher = 'CN=ArchiveX Development'

function Get-RepoRoot { $script:RepoRoot }

function Write-Step([string]$Message) {
    Write-Host ''
    Write-Host ("==> {0}" -f $Message) -ForegroundColor Cyan
}

function Write-Ok([string]$Message) { Write-Host ("    OK  {0}" -f $Message) -ForegroundColor Green }

function Invoke-Native {
    <# Runs a native command with an argument array and throws when it exits nonzero. #>
    param(
        [Parameter(Mandatory)][string]$FilePath,
        [string[]]$Arguments = @(),
        [string]$What = $FilePath
    )
    Write-Host ("    > {0} {1}" -f $FilePath, (($Arguments | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }) -join ' '))
    & $FilePath @Arguments
    $code = $LASTEXITCODE
    if ($code -ne 0) { throw ("{0} failed with exit code {1}." -f $What, $code) }
}

function Get-ArchiveXVersionInfo {
    <# Reads the central version policy from Directory.Build.props (single source of truth). #>
    param([string]$PropsPath = (Join-Path $script:RepoRoot 'Directory.Build.props'))
    if (-not (Test-Path -LiteralPath $PropsPath)) { throw "Version file not found: $PropsPath" }
    [xml]$props = Get-Content -LiteralPath $PropsPath -Raw
    $get = {
        param($name)
        $node = $props.Project.PropertyGroup | ForEach-Object { $_.SelectSingleNode($name) } | Where-Object { $_ } | Select-Object -First 1
        if (-not $node) { throw "Directory.Build.props does not define $name." }
        $node.InnerText.Trim()
    }
    $prefix = & $get 'ArchiveXVersionPrefix'
    $suffix = & $get 'ArchiveXVersionSuffix'
    $revision = & $get 'ArchiveXPackageRevision'
    New-ArchiveXVersionInfo -Prefix $prefix -Suffix $suffix -Revision $revision
}

function New-ArchiveXVersionInfo {
    <# Validates version parts against the policy (docs/RELEASE.md) and MSIX numeric limits. #>
    param(
        [Parameter(Mandatory)][string]$Prefix,
        [AllowEmptyString()][string]$Suffix = '',
        [Parameter(Mandatory)][string]$Revision
    )
    if ($Prefix -notmatch '^(0|[1-9]\d{0,4})\.(0|[1-9]\d{0,4})\.(0|[1-9]\d{0,4})$') {
        throw "Version prefix '$Prefix' must be Major.Minor.Patch with numeric parts and no leading zeros."
    }
    $parts = $Prefix.Split('.') | ForEach-Object { [int]$_ }
    if ($Revision -notmatch '^(0|[1-9]\d{0,4})$') { throw "Package revision '$Revision' must be a whole number." }
    foreach ($p in @($parts + [int]$Revision)) {
        if ($p -gt 65535) { throw "Version part $p exceeds the MSIX limit of 65535." }
    }
    if ($Suffix -and $Suffix -notmatch '^[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*$') {
        throw "Pre-release label '$Suffix' may contain only letters, digits, '-' and '.'."
    }
    $semantic = if ($Suffix) { "$Prefix-$Suffix" } else { $Prefix }
    [pscustomobject]@{
        Prefix         = $Prefix
        Suffix         = $Suffix
        Revision       = [int]$Revision
        Semantic       = $semantic
        PackageVersion = "$Prefix.$Revision"
        IsPreRelease   = [bool]$Suffix
    }
}

function Get-PackagePublisherId {
    <# Windows' publisher id: Crockford base32 of the first 8 bytes of SHA-256(UTF-16LE publisher), 13 characters. #>
    param([Parameter(Mandatory)][string]$Publisher)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try { $hash = $sha.ComputeHash([System.Text.Encoding]::Unicode.GetBytes($Publisher)) } finally { $sha.Dispose() }
    $bits = ($hash[0..7] | ForEach-Object { [Convert]::ToString($_, 2).PadLeft(8, '0') }) -join ''
    $bits += '0'
    $alphabet = '0123456789abcdefghjkmnpqrstvwxyz'
    $id = ''
    for ($i = 0; $i -lt 65; $i += 5) { $id += $alphabet[[Convert]::ToInt32($bits.Substring($i, 5), 2)] }
    $id
}

function Get-PackageFamilyName {
    param([Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][string]$Publisher)
    "{0}_{1}" -f $Name, (Get-PackagePublisherId -Publisher $Publisher)
}

function Find-SdkTool {
    <# Locates makeappx/signtool from the pinned Microsoft.Windows.SDK.BuildTools NuGet package (no Windows SDK install needed). #>
    param([Parameter(Mandatory)][ValidateSet('makeappx.exe', 'signtool.exe', 'makepri.exe')][string]$Name)
    [xml]$packages = Get-Content -LiteralPath (Join-Path $script:RepoRoot 'Directory.Packages.props') -Raw
    $version = ($packages.Project.ItemGroup.PackageVersion | Where-Object { $_.Include -eq 'Microsoft.Windows.SDK.BuildTools' }).Version
    if (-not $version) { throw 'Microsoft.Windows.SDK.BuildTools is not pinned in Directory.Packages.props.' }
    $nuget = if ($env:NUGET_PACKAGES) { $env:NUGET_PACKAGES } else { Join-Path $env:USERPROFILE '.nuget\packages' }
    $root = Join-Path $nuget ("microsoft.windows.sdk.buildtools\{0}\bin" -f $version)
    $tool = Get-ChildItem -LiteralPath $root -Recurse -Filter $Name -ErrorAction SilentlyContinue |
        Where-Object { $_.Directory.Name -eq 'x64' } | Sort-Object FullName -Descending | Select-Object -First 1
    if (-not $tool) { throw "$Name was not found under $root. Run 'dotnet restore ArchiveX.sln' first." }
    $tool.FullName
}

function Get-FileSha256([Parameter(Mandatory)][string]$Path) {
    (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Test-ArchiveXManifestXml {
    <#
      Validates a packaged AppxManifest.xml (or the generated manifest) against the release policy.
      Returns a list of problems; empty means valid. Checks only facts that matter for safety and identity.
    #>
    param(
        [Parameter(Mandatory)][string]$ManifestPath,
        [string]$ExpectedVersion,
        [string]$ExpectedPublisher,
        [string]$PackageRoot
    )
    $problems = New-Object System.Collections.Generic.List[string]
    if (-not (Test-Path -LiteralPath $ManifestPath)) { $problems.Add("Manifest not found: $ManifestPath"); return , $problems }
    [xml]$xml = Get-Content -LiteralPath $ManifestPath -Raw
    $ns = New-Object System.Xml.XmlNamespaceManager($xml.NameTable)
    $ns.AddNamespace('m', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10')
    $ns.AddNamespace('uap', 'http://schemas.microsoft.com/appx/manifest/uap/windows10')
    $ns.AddNamespace('rescap', 'http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities')
    $ns.AddNamespace('desktop6', 'http://schemas.microsoft.com/appx/manifest/desktop/windows10/6')

    $identity = $xml.SelectSingleNode('/m:Package/m:Identity', $ns)
    if (-not $identity) { $problems.Add('Identity element missing.'); return , $problems }
    if ($identity.GetAttribute('Name') -ne 'ArchiveX') { $problems.Add("Identity Name is '$($identity.GetAttribute('Name'))', expected 'ArchiveX'.") }
    if ($identity.GetAttribute('ProcessorArchitecture') -ne 'x64') { $problems.Add("ProcessorArchitecture is '$($identity.GetAttribute('ProcessorArchitecture'))', expected 'x64'.") }
    if ($identity.GetAttribute('Version') -notmatch '^\d{1,5}\.\d{1,5}\.\d{1,5}\.\d{1,5}$') { $problems.Add("Identity Version '$($identity.GetAttribute('Version'))' is not four-part numeric.") }
    if ($ExpectedVersion -and $identity.GetAttribute('Version') -ne $ExpectedVersion) { $problems.Add("Identity Version is $($identity.GetAttribute('Version')), expected $ExpectedVersion.") }
    if ($ExpectedPublisher -and $identity.GetAttribute('Publisher') -ne $ExpectedPublisher) { $problems.Add("Publisher is '$($identity.GetAttribute('Publisher'))', expected '$ExpectedPublisher'.") }

    $display = $xml.SelectSingleNode('/m:Package/m:Properties/m:DisplayName', $ns)
    if (-not $display -or $display.InnerText -ne 'ArchiveX') { $problems.Add('DisplayName must be ArchiveX.') }
    $virt = $xml.SelectSingleNode('/m:Package/m:Properties/desktop6:FileSystemWriteVirtualization', $ns)
    if (-not $virt -or $virt.InnerText -ne 'disabled') {
        $problems.Add('desktop6:FileSystemWriteVirtualization must be "disabled" (otherwise user data would be deleted at uninstall).')
    }

    $family = $xml.SelectSingleNode('/m:Package/m:Dependencies/m:TargetDeviceFamily', $ns)
    if (-not $family -or $family.GetAttribute('Name') -ne 'Windows.Desktop') { $problems.Add('TargetDeviceFamily must be Windows.Desktop.') }
    elseif ([version]$family.GetAttribute('MinVersion') -lt [version]'10.0.19041.0') { $problems.Add("MinVersion $($family.GetAttribute('MinVersion')) is below 10.0.19041.0 (needed for desktop6).") }

    $apps = @($xml.SelectNodes('/m:Package/m:Applications/m:Application', $ns))
    if ($apps.Count -ne 1) { $problems.Add("Expected exactly one Application, found $($apps.Count).") }
    foreach ($app in $apps) {
        if ($app.GetAttribute('Executable') -ne 'ArchiveX.exe') { $problems.Add("Application Executable is '$($app.GetAttribute('Executable'))', expected ArchiveX.exe.") }
        if ($app.GetAttribute('EntryPoint') -ne 'Windows.FullTrustApplication') { $problems.Add('Application EntryPoint must be Windows.FullTrustApplication.') }
        $visual = $app.SelectSingleNode('uap:VisualElements', $ns)
        if (-not $visual) { $problems.Add('uap:VisualElements missing (no Start menu entry).') }
        elseif ($visual.GetAttribute('AppListEntry') -eq 'none') { $problems.Add('AppListEntry="none" would hide ArchiveX from the Start menu.') }
        if ($PackageRoot) {
            if (-not (Test-Path -LiteralPath (Join-Path $PackageRoot $app.GetAttribute('Executable')))) { $problems.Add("Executable $($app.GetAttribute('Executable')) is not in the package.") }
            if ($visual) {
                foreach ($logo in @($visual.GetAttribute('Square150x150Logo'), $visual.GetAttribute('Square44x44Logo'))) {
                    $base = [System.IO.Path]::GetFileNameWithoutExtension($logo)
                    $dir = Join-Path $PackageRoot ([System.IO.Path]::GetDirectoryName($logo))
                    if (-not (Get-ChildItem -LiteralPath $dir -Filter "$base*.png" -ErrorAction SilentlyContinue)) { $problems.Add("Logo $logo has no image in the package.") }
                }
            }
        }
    }

    $declared = @($xml.SelectNodes('/m:Package/m:Capabilities/*', $ns) | ForEach-Object { $_.GetAttribute('Name') })
    foreach ($cap in $declared) {
        if ($script:AllowedCapabilities -notcontains $cap) { $problems.Add("Capability '$cap' is not allowed by the release policy.") }
    }
    if ($declared -notcontains 'runFullTrust') { $problems.Add('runFullTrust capability missing.') }

    $extensions = @($xml.SelectNodes('/m:Package/m:Applications/m:Application/m:Extensions/*', $ns))
    foreach ($ext in $extensions) { $problems.Add("Unexpected application extension '$($ext.GetAttribute('Category'))' (review docs/PACKAGING.md before adding one).") }
    return , $problems
}

function Test-ForbiddenPackageContent {
    <# Files that must never ship in a package: signing material, user data, local configuration. #>
    param([Parameter(Mandatory)][string]$PackageRoot)
    $patterns = @('*.pfx', '*.p12', '*.pvk', '*.snk', '*.key', '*.pem', '*.db', '*.db-wal', '*.db-shm', '*.sqlite', 'settings.json',
        'archivex-data.json', '*.env', '.env', '*.pdb', '*.log',
        # Phase 13.1: test-only executables and test assemblies never ship (the fault-injection worker host above all).
        'ArchiveX.MediaWorker.TestHost*', 'ArchiveX.CrashHelper*', '*.Tests.dll', 'xunit*.dll',
        # Phase 17: no plugin ships in the package — not the examples, not the fault-injection test plugin, no plugin package.
        'ArchiveX.Sample.*', 'ArchiveX.Plugin.FaultSample*', '*.axplugin', 'archivex-plugin.json')
    $found = foreach ($p in $patterns) { Get-ChildItem -LiteralPath $PackageRoot -Recurse -Force -Filter $p -File -ErrorAction SilentlyContinue }
    @($found | ForEach-Object { $_.FullName.Substring($PackageRoot.Length).TrimStart('\') } | Sort-Object -Unique)
}

function Read-ChecksumFile {
    param([Parameter(Mandatory)][string]$Path)
    $entries = @{}
    foreach ($line in Get-Content -LiteralPath $Path) {
        if (-not $line.Trim()) { continue }
        if ($line -notmatch '^(?<hash>[0-9a-f]{64}) \*?(?<name>.+)$') { throw "Malformed checksum line: $line" }
        $entries[$Matches['name']] = $Matches['hash']
    }
    $entries
}

Export-ModuleMember -Function Get-RepoRoot, Write-Step, Write-Ok, Invoke-Native, Get-ArchiveXVersionInfo, New-ArchiveXVersionInfo,
    Get-PackagePublisherId, Get-PackageFamilyName, Find-SdkTool, Get-FileSha256, Test-ArchiveXManifestXml, Test-ForbiddenPackageContent,
    Read-ChecksumFile -Variable DevelopmentPublisher, AllowedCapabilities
