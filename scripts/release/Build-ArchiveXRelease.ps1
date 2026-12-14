<#
.SYNOPSIS
  Repeatable ArchiveX release pipeline: clean Release build -> full test suite -> MSIX package -> package verification
  -> (optional) signing -> artifacts with SHA-256 checksums and a release manifest.

.DESCRIPTION
  Version values come from Directory.Build.props unless overridden here (overrides are validated and recorded in the
  release manifest). Every step stops the script with a nonzero exit code on failure. No credentials are embedded:
  signing uses a certificate from the current user's store (thumbprint) and is skipped unless asked for.
  Output layout (default artifacts\<semantic version>\):
    ArchiveX_<package version>_x64[_dev-signed|_unsigned].msix
    SHA256SUMS.txt          sha256 of every artifact (sha256sum format)
    release-manifest.json   versions, commit, toolchain, publisher, package family name, test summary, hashes
    RELEASE_NOTES.md        copy of docs/release-notes/<semantic version>.md when it exists

.PARAMETER OutputDirectory   Where artifacts go (created; must be empty or absent unless -Force).
.PARAMETER VersionPrefix     Override Major.Minor.Patch (controlled fixtures such as the upgrade test only).
.PARAMETER VersionSuffix     Override the pre-release label ('' for final).
.PARAMETER PackageRevision   Override the MSIX fourth field.
.PARAMETER Publisher         Package publisher; must equal the signing certificate subject. Default CN=ArchiveX Development.
.PARAMETER SigningThumbprint Thumbprint of a code-signing certificate in Cert:\CurrentUser\My. Omit for an unsigned package.
.PARAMETER TimestampUrl      RFC 3161 timestamp server for production signing (omit for development signing).
.PARAMETER SkipTests         Skip the test suite (recorded in the manifest; never for a release).
.PARAMETER Force             Allow an output directory that holds an earlier release: its artifacts (ArchiveX_*.msix, RELEASE_NOTES.md,
                             SHA256SUMS.txt, release-manifest.json) are removed first; any other file stops the build (CHECK2-029).
.PARAMETER AllowDirty        Build from a working tree with uncommitted changes (development only; recorded in the manifest).
#>
[CmdletBinding()]
param(
    [string]$OutputDirectory,
    [string]$VersionPrefix,
    [string]$VersionSuffix,
    [string]$PackageRevision,
    [string]$Publisher,
    [string]$SigningThumbprint,
    [string]$TimestampUrl,
    [switch]$SkipTests,
    [switch]$Force,
    [switch]$AllowDirty
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
Import-Module (Join-Path $here 'ArchiveX.Release.psm1') -Force

$started = Get-Date
$stage = $null
try {
    $repo = Get-RepoRoot
    Set-Location -LiteralPath $repo

    $stage = 'resolve version'
    Write-Step 'Resolving version'
    $base = Get-ArchiveXVersionInfo
    $overridden = $PSBoundParameters.ContainsKey('VersionPrefix') -or $PSBoundParameters.ContainsKey('VersionSuffix') -or $PSBoundParameters.ContainsKey('PackageRevision')
    $version = New-ArchiveXVersionInfo `
        -Prefix ($(if ($PSBoundParameters.ContainsKey('VersionPrefix')) { $VersionPrefix } else { $base.Prefix })) `
        -Suffix ($(if ($PSBoundParameters.ContainsKey('VersionSuffix')) { $VersionSuffix } else { $base.Suffix })) `
        -Revision ($(if ($PSBoundParameters.ContainsKey('PackageRevision')) { $PackageRevision } else { [string]$base.Revision }))
    if (-not $Publisher) { $Publisher = $DevelopmentPublisher }
    $family = Get-PackageFamilyName -Name 'ArchiveX' -Publisher $Publisher
    Write-Ok ("{0} (package {1}){2}" -f $version.Semantic, $version.PackageVersion, $(if ($overridden) { ' [OVERRIDDEN]' } else { '' }))
    Write-Ok "publisher '$Publisher' -> family $family"

    $stage = 'check tools'
    Write-Step 'Checking toolchain'
    $dotnetVersion = (& dotnet --version)
    if ($LASTEXITCODE -ne 0) { throw 'dotnet is not available.' }
    Write-Ok ".NET SDK $dotnetVersion"
    $commit = (& git rev-parse HEAD 2>$null)
    if ($LASTEXITCODE -ne 0 -or -not $commit) { throw 'git rev-parse HEAD failed; run from a git checkout.' }
    $commit = $commit.Trim()
    $dirty = [bool](& git status --porcelain)
    $short = $commit.Substring(0, 8)
    Write-Ok ("commit {0}{1}" -f $short, $(if ($dirty) { ' (working tree has uncommitted changes)' } else { '' }))

    if (-not $OutputDirectory) { $OutputDirectory = Join-Path $repo ("artifacts\" + $version.Semantic) }
    $OutputDirectory = [System.IO.Path]::GetFullPath($OutputDirectory)
    if ((Test-Path -LiteralPath $OutputDirectory) -and (Get-ChildItem -LiteralPath $OutputDirectory -Force | Select-Object -First 1) -and -not $Force) {
        throw "Output directory is not empty: $OutputDirectory (use -Force to replace artifacts)."
    }
    # Check #2 (CHECK2-029, AUD-024): the manifest names a commit, so the build must be that commit unless explicitly allowed.
    if ($dirty -and -not $AllowDirty) { throw 'The working tree has uncommitted changes; commit them or pass -AllowDirty (development builds only).' }
    if ($Force -and (Test-Path -LiteralPath $OutputDirectory)) {
        # CHECK2-029 (AUD-024): stale artifacts of an earlier run never end up in this run's manifest and checksums. Every check comes
        # first: a folder that holds anything else (a mistyped path, Downloads…) is refused before a single file is removed.
        $isArtifact = { param($f) -not $f.PSIsContainer -and ($f.Name -like 'ArchiveX_*.msix' -or $f.Name -in @('RELEASE_NOTES.md', 'SHA256SUMS.txt', 'release-manifest.json')) }
        $entries = @(Get-ChildItem -LiteralPath $OutputDirectory -Force)
        $other = @($entries | Where-Object { -not (& $isArtifact $_) })
        if ($other.Count -gt 0) { throw "Output directory holds files that are not release artifacts: $(($other | ForEach-Object Name) -join ', ')" }
        $entries | Where-Object { & $isArtifact $_ } | Remove-Item -Force
    }
    New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null

    $msbuildVersion = @(
        "-p:ArchiveXVersionPrefix=$($version.Prefix)",
        "-p:ArchiveXVersionSuffix=$($version.Suffix)",
        "-p:ArchiveXPackageRevision=$($version.Revision)",
        "-p:SourceRevisionId=$short"
    )
    if (-not $version.Suffix) { $msbuildVersion += '-p:ArchiveXFinalRelease=true' }

    $stage = 'build'
    Write-Step 'Clean Release build (warnings are errors)'
    Invoke-Native -FilePath 'dotnet' -Arguments (@('build', 'ArchiveX.sln', '-c', 'Release', '--no-incremental', '-warnaserror', '-nologo', '-v:minimal') + $msbuildVersion) -What 'Release build'
    Write-Ok 'build succeeded'

    $testSummary = 'skipped'
    if ($SkipTests) {
        Write-Warning 'Tests skipped (-SkipTests). Do not publish this build as a release.'
    }
    else {
        $stage = 'tests'
        Write-Step 'Full test suite'
        $testLog = Join-Path ([System.IO.Path]::GetTempPath()) ("ArchiveX.ReleaseTests." + [guid]::NewGuid().ToString('N') + '.log')
        # English, uncoloured runner output so the summary can be parsed the same way on every machine.
        $previousLanguage = $env:DOTNET_CLI_UI_LANGUAGE
        $env:DOTNET_CLI_UI_LANGUAGE = 'en'
        try {
            & dotnet test --solution ArchiveX.sln -c Release --no-build 2>&1 | Tee-Object -FilePath $testLog | Out-Host
            $testExit = $LASTEXITCODE
        }
        finally { $env:DOTNET_CLI_UI_LANGUAGE = $previousLanguage }
        $text = (Get-Content -LiteralPath $testLog -Raw) -replace "\x1B\[[0-9;]*m", ''
        Remove-Item -LiteralPath $testLog -Force -ErrorAction SilentlyContinue
        if ($testExit -ne 0) { throw "Tests failed (exit code $testExit)." }
        $numbers = [regex]::Matches($text, '(?m)^\s*(total|failed|succeeded|skipped):\s*(\d+)')
        $testSummary = ($numbers | ForEach-Object { "$($_.Groups[1].Value)=$($_.Groups[2].Value)" }) -join ', '
        # CHECK2-029 (AUD-024): a summary that cannot be read, reports no tests or reports failures is not a pass.
        $counts = @{}; foreach ($m in $numbers) { $counts[$m.Groups[1].Value] = [int]$m.Groups[2].Value }
        if (-not $counts.ContainsKey('total') -or $counts['total'] -le 0 -or -not $counts.ContainsKey('failed') -or $counts['failed'] -ne 0) {
            throw "The test summary is missing or not a pass ('$testSummary')."
        }
        Write-Ok "tests passed ($testSummary)"
    }

    $stage = 'package'
    Write-Step 'Building MSIX'
    $packageDir = Join-Path ([System.IO.Path]::GetTempPath()) ("ArchiveX.Package." + [guid]::NewGuid().ToString('N'))
    # CHECK2-029 (AUD-024): Windows PowerShell quotes an argument with a space; a single trailing backslash would then escape the closing
    # quote, so the trailing separator is doubled in that case only (the program receives one).
    Invoke-Native -FilePath 'dotnet' -Arguments (@('publish', 'src\ArchiveX.App\ArchiveX.App.csproj', '-c', 'Release', '-p:Platform=x64',
            '-p:ArchiveXPackage=true', "-p:ArchiveXPackagePublisher=$Publisher", ("-p:AppxPackageDir=" + $packageDir + $(if ($packageDir -match '\s') { '\\' } else { '\' })), '-warnaserror', '-nologo', '-v:minimal') + $msbuildVersion) -What 'MSIX packaging'
    $built = @(Get-ChildItem -LiteralPath $packageDir -Recurse -Filter '*.msix')
    if ($built.Count -ne 1) { throw "Expected one .msix in $packageDir, found $($built.Count)." }

    $label = if ($SigningThumbprint) { if ($Publisher -eq $DevelopmentPublisher) { 'dev-signed' } else { 'signed' } } else { 'unsigned' }
    $artifactName = "ArchiveX_$($version.PackageVersion)_x64_$label.msix"
    $artifact = Join-Path $OutputDirectory $artifactName
    Copy-Item -LiteralPath $built[0].FullName -Destination $artifact -Force
    Remove-Item -LiteralPath $packageDir -Recurse -Force
    Write-Ok $artifactName

    if ($SigningThumbprint) {
        $stage = 'sign'
        Write-Step 'Signing'
        $signArgs = @{ Path = $artifact; Thumbprint = $SigningThumbprint }
        if ($TimestampUrl) { $signArgs.TimestampUrl = $TimestampUrl }
        & (Join-Path $here 'Sign-ArchiveXPackage.ps1') @signArgs
        if ($LASTEXITCODE -ne 0) { throw 'Signing failed.' }
    }

    $stage = 'verify'
    Write-Step 'Verifying package'
    $verifyArgs = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $here 'Test-ArchiveXPackage.ps1'), '-Path', $artifact,
        '-ExpectedVersion', $version.PackageVersion, '-ExpectedPublisher', $Publisher)
    # A signed package must also carry a signature that this machine trusts (signtool verify /pa).
    if ($SigningThumbprint) { $verifyArgs += '-RequireSignature' }
    & powershell.exe @verifyArgs
    if ($LASTEXITCODE -ne 0) { throw 'Package verification failed.' }

    $stage = 'notes'
    $notesSource = Join-Path $repo ("docs\release-notes\{0}.md" -f $version.Semantic)
    if (Test-Path -LiteralPath $notesSource) { Copy-Item -LiteralPath $notesSource -Destination (Join-Path $OutputDirectory 'RELEASE_NOTES.md') -Force }
    else { Write-Warning "No release notes at $notesSource" }

    $stage = 'checksums'
    Write-Step 'Checksums and release manifest'
    $files = @(Get-ChildItem -LiteralPath $OutputDirectory -File | Where-Object { $_.Name -notin @('SHA256SUMS.txt', 'release-manifest.json') } | Sort-Object Name)
    $hashes = [ordered]@{}
    foreach ($f in $files) { $hashes[$f.Name] = Get-FileSha256 $f.FullName }

    $manifest = [ordered]@{
        formatVersion       = 1
        product             = 'ArchiveX'
        version             = $version.Semantic
        packageVersion      = $version.PackageVersion
        preRelease          = $version.IsPreRelease
        versionOverridden   = $overridden
        packageName         = 'ArchiveX'
        publisher           = $Publisher
        packageFamilyName   = $family
        architecture        = 'x64'
        signing             = $label
        commit              = $commit
        workingTreeDirty    = $dirty
        dotnetSdk           = $dotnetVersion
        builtUtc            = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')
        tests               = $testSummary
        artifacts           = @($files | ForEach-Object { [ordered]@{ name = $_.Name; bytes = $_.Length; sha256 = $hashes[$_.Name] } })
    }
    $manifestPath = Join-Path $OutputDirectory 'release-manifest.json'
    ($manifest | ConvertTo-Json -Depth 5) | Set-Content -LiteralPath $manifestPath -Encoding UTF8
    $hashes['release-manifest.json'] = Get-FileSha256 $manifestPath
    $sums = $hashes.Keys | Sort-Object | ForEach-Object { "{0} *{1}" -f $hashes[$_], $_ }
    [System.IO.File]::WriteAllLines((Join-Path $OutputDirectory 'SHA256SUMS.txt'), [string[]]$sums)
    foreach ($k in ($hashes.Keys | Sort-Object)) { Write-Ok ("{0}  {1}" -f $hashes[$k], $k) }

    $stage = 'verify artifacts'
    & powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $here 'Test-ArchiveXReleaseArtifacts.ps1') -Directory $OutputDirectory
    if ($LASTEXITCODE -ne 0) { throw 'Artifact verification failed.' }

    Write-Host ''
    Write-Host ("Release artifacts ready in {0} ({1:N0} s)" -f $OutputDirectory, ((Get-Date) - $started).TotalSeconds) -ForegroundColor Green
    if ($label -eq 'unsigned') { Write-Host 'NOTE: unsigned packages cannot be installed. Sign with Sign-ArchiveXPackage.ps1 (docs/PACKAGING.md).' -ForegroundColor Yellow }
    exit 0
}
catch {
    Write-Host ''
    Write-Host ("RELEASE FAILED at '{0}': {1}" -f $stage, $_.Exception.Message) -ForegroundColor Red
    exit 1
}
