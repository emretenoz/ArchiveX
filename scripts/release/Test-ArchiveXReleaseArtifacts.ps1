<#
.SYNOPSIS
  Verifies a release artifact directory (local or downloaded from CI): every file listed in SHA256SUMS.txt exists and
  matches, no unlisted files are present, and release-manifest.json agrees with the checksums. Exits 0 or 1.

.PARAMETER Directory  Folder containing SHA256SUMS.txt, release-manifest.json and the artifacts.
#>
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Directory)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) 'ArchiveX.Release.psm1') -Force

try {
    if (-not (Test-Path -LiteralPath $Directory -PathType Container)) { throw "Artifact directory not found: $Directory" }
    $Directory = (Resolve-Path -LiteralPath $Directory).Path
    Write-Step "Verifying release artifacts in $Directory"
    $sumsPath = Join-Path $Directory 'SHA256SUMS.txt'
    $manifestPath = Join-Path $Directory 'release-manifest.json'
    if (-not (Test-Path -LiteralPath $sumsPath)) { throw 'SHA256SUMS.txt is missing.' }
    if (-not (Test-Path -LiteralPath $manifestPath)) { throw 'release-manifest.json is missing.' }

    $problems = New-Object System.Collections.Generic.List[string]
    $sums = Read-ChecksumFile -Path $sumsPath
    foreach ($name in $sums.Keys) {
        if ($name -match '[\\/]' -or $name -match '^\.\.') { $problems.Add("Checksum entry with a path is not allowed: $name"); continue }
        $file = Join-Path $Directory $name
        if (-not (Test-Path -LiteralPath $file -PathType Leaf)) { $problems.Add("Listed but missing: $name"); continue }
        $actual = Get-FileSha256 $file
        if ($actual -ne $sums[$name]) { $problems.Add("Checksum mismatch: $name (expected $($sums[$name]), actual $actual)") }
        else { Write-Ok "$name" }
    }
    foreach ($f in Get-ChildItem -LiteralPath $Directory -File) {
        if ($f.Name -ne 'SHA256SUMS.txt' -and -not $sums.ContainsKey($f.Name)) { $problems.Add("Unlisted file: $($f.Name)") }
    }

    $manifest = Get-Content -LiteralPath $manifestPath -Raw | ConvertFrom-Json
    if ($manifest.product -ne 'ArchiveX') { $problems.Add('release-manifest.json: product is not ArchiveX.') }
    if (-not $manifest.version -or -not $manifest.packageVersion) { $problems.Add('release-manifest.json: version fields missing.') }
    else {
        try {
            $parts = $manifest.version.Split('+')[0].Split('-', 2)
            $v = New-ArchiveXVersionInfo -Prefix $parts[0] -Suffix ($(if ($parts.Count -gt 1) { $parts[1] } else { '' })) -Revision $manifest.packageVersion.Split('.')[3]
            if ($v.PackageVersion -ne $manifest.packageVersion) { $problems.Add("release-manifest.json: packageVersion $($manifest.packageVersion) does not match version $($manifest.version).") }
        }
        catch { $problems.Add("release-manifest.json: $($_.Exception.Message)") }
    }
    if ($manifest.packageFamilyName -ne (Get-PackageFamilyName -Name 'ArchiveX' -Publisher $manifest.publisher)) {
        $problems.Add('release-manifest.json: packageFamilyName does not match the publisher.')
    }
    $msix = @($manifest.artifacts | Where-Object { $_.name -like '*.msix' })
    if ($msix.Count -lt 1) { $problems.Add('release-manifest.json lists no .msix artifact.') }
    foreach ($a in $manifest.artifacts) {
        if (-not $sums.ContainsKey($a.name)) { $problems.Add("release-manifest.json lists $($a.name), which has no checksum.") }
        elseif ($sums[$a.name] -ne $a.sha256) { $problems.Add("release-manifest.json hash for $($a.name) differs from SHA256SUMS.txt.") }
    }

    if ($problems.Count -gt 0) {
        foreach ($p in $problems) { Write-Host "    FAIL $p" -ForegroundColor Red }
        throw ("{0} problem(s) found." -f $problems.Count)
    }
    Write-Host ("Artifacts verified: ArchiveX {0} (package {1}, {2})." -f $manifest.version, $manifest.packageVersion, $manifest.signing) -ForegroundColor Green
    exit 0
}
catch {
    Write-Host ("ERROR: {0}" -f $_.Exception.Message) -ForegroundColor Red
    exit 1
}
