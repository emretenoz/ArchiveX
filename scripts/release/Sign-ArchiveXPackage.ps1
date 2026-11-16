<#
.SYNOPSIS
  Signs an ArchiveX .msix with a code-signing certificate from the current user's certificate store.

.DESCRIPTION
  The private key never leaves the certificate store: signtool references it by thumbprint (/sha1). No password, PFX or
  secret is read from the repository. Before signing, the certificate subject is compared with the package publisher;
  Windows rejects a package whose publisher differs from its signer, so a mismatch stops here with a clear message.
  CI signing (future) imports the certificate from a protected GitHub secret into the runner's store first
  (docs/PACKAGING.md); this script stays the same.

.PARAMETER Path          The .msix to sign (signed in place).
.PARAMETER Thumbprint    Certificate thumbprint in Cert:\CurrentUser\My.
.PARAMETER TimestampUrl  RFC 3161 timestamp server. Required for production signatures; optional for development.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Path,
    [Parameter(Mandatory)][string]$Thumbprint,
    [string]$TimestampUrl
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) 'ArchiveX.Release.psm1') -Force

$work = $null
try {
    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) { throw "Package not found: $Path" }
    $Path = (Resolve-Path -LiteralPath $Path).Path
    $Thumbprint = ($Thumbprint -replace '\s', '').ToUpperInvariant()
    if ($Thumbprint -notmatch '^[0-9A-F]{40}$') { throw 'Thumbprint must be 40 hexadecimal characters.' }
    $cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$Thumbprint" -ErrorAction SilentlyContinue
    if (-not $cert) { throw "No certificate with thumbprint $Thumbprint in Cert:\CurrentUser\My." }
    if (-not $cert.HasPrivateKey) { throw 'The certificate has no private key in this store.' }
    if ($cert.NotAfter -lt (Get-Date)) { throw "The certificate expired on $($cert.NotAfter)." }
    $codeSigning = $cert.EnhancedKeyUsageList | Where-Object { $_.ObjectId -eq '1.3.6.1.5.5.7.3.3' }
    if (-not $codeSigning) { throw 'The certificate is not valid for code signing (EKU 1.3.6.1.5.5.7.3.3).' }

    Write-Step "Signing $(Split-Path -Leaf $Path)"
    $work = Join-Path ([System.IO.Path]::GetTempPath()) ("ArchiveX.Sign." + [guid]::NewGuid().ToString('N'))
    $makeappx = Find-SdkTool 'makeappx.exe'
    Invoke-Native -FilePath $makeappx -Arguments @('unpack', '/p', $Path, '/d', $work, '/o', '/nv') -What 'makeappx unpack' | Out-Null
    [xml]$xml = Get-Content -LiteralPath (Join-Path $work 'AppxManifest.xml') -Raw
    $publisher = $xml.Package.Identity.Publisher
    if ($cert.Subject -ne $publisher) {
        throw "Certificate subject '$($cert.Subject)' does not equal the package publisher '$publisher'. Rebuild with -Publisher '$($cert.Subject)' or use the matching certificate."
    }

    $signtool = Find-SdkTool 'signtool.exe'
    $arguments = @('sign', '/fd', 'SHA256', '/sha1', $Thumbprint, '/s', 'My')
    if ($TimestampUrl) { $arguments += @('/tr', $TimestampUrl, '/td', 'SHA256') }
    else { Write-Warning 'No timestamp: the signature becomes invalid when the certificate expires (acceptable for development only).' }
    $arguments += $Path
    Invoke-Native -FilePath $signtool -Arguments $arguments -What 'signtool sign'
    Write-Ok "signed by $($cert.Subject) (expires $($cert.NotAfter.ToString('yyyy-MM-dd')))"
    exit 0
}
catch {
    Write-Host ("ERROR: {0}" -f $_.Exception.Message) -ForegroundColor Red
    exit 1
}
finally {
    if ($work -and (Test-Path -LiteralPath $work)) { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
}
