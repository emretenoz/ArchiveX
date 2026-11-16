<#
.SYNOPSIS
  Creates a self-signed DEVELOPMENT code-signing certificate for ArchiveX test packages.

.DESCRIPTION
  DEVELOPMENT ONLY. This is not a production certificate and must never be used to distribute ArchiveX to other people.
  - Subject: CN=ArchiveX Development (must equal the package publisher).
  - Stored in Cert:\CurrentUser\My with a NON-EXPORTABLE private key; nothing is written to the repository.
  - Exports only the PUBLIC certificate (.cer) to -PublicCertificatePath (default: %USERPROFILE%\ArchiveX-dev-signing).
  - Valid for 1 year.
  The script does NOT trust the certificate. Trusting it is a machine security decision that needs an elevated prompt;
  the script prints the exact command for you to review and run yourself. Remove the trust when you are done
  (docs/PACKAGING.md, "Removing the development certificate").

.PARAMETER PublicCertificatePath  Folder for the exported public .cer file (outside the repository).
#>
[CmdletBinding()]
param([string]$PublicCertificatePath = (Join-Path $env:USERPROFILE 'ArchiveX-dev-signing'))

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) 'ArchiveX.Release.psm1') -Force

try {
    $repo = Get-RepoRoot
    $target = [System.IO.Path]::GetFullPath($PublicCertificatePath)
    if ($target.StartsWith($repo, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw 'Refusing to write certificate files inside the repository.'
    }

    $existing = @(Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq $DevelopmentPublisher -and $_.NotAfter -gt (Get-Date) -and $_.HasPrivateKey })
    if ($existing.Count -gt 0) {
        $cert = $existing | Sort-Object NotAfter -Descending | Select-Object -First 1
        Write-Ok "reusing existing development certificate $($cert.Thumbprint) (expires $($cert.NotAfter.ToString('yyyy-MM-dd')))"
    }
    else {
        $cert = New-SelfSignedCertificate -Type Custom -Subject $DevelopmentPublisher -FriendlyName 'ArchiveX development package signing (NOT for distribution)' `
            -KeyUsage DigitalSignature -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 -KeyExportPolicy NonExportable `
            -CertStoreLocation 'Cert:\CurrentUser\My' -NotAfter (Get-Date).AddYears(1) `
            -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
        Write-Ok "created development certificate $($cert.Thumbprint) in Cert:\CurrentUser\My (private key not exportable)"
    }

    New-Item -ItemType Directory -Force -Path $target | Out-Null
    $cer = Join-Path $target 'ArchiveX-Development.cer'
    Export-Certificate -Cert $cert -FilePath $cer -Type CERT | Out-Null
    Write-Ok "public certificate: $cer"
    Write-Host ''
    Write-Host 'To install development packages, trust this certificate on THIS machine (elevated PowerShell, your decision):' -ForegroundColor Yellow
    Write-Host ("    Import-Certificate -FilePath `"{0}`" -CertStoreLocation Cert:\LocalMachine\TrustedPeople" -f $cer)
    Write-Host 'Undo later with:'
    Write-Host ("    Get-ChildItem Cert:\LocalMachine\TrustedPeople | Where-Object Thumbprint -eq '{0}' | Remove-Item" -f $cert.Thumbprint)
    Write-Host ''
    Write-Host "Thumbprint for signing: $($cert.Thumbprint)"
    exit 0
}
catch {
    Write-Host ("ERROR: {0}" -f $_.Exception.Message) -ForegroundColor Red
    exit 1
}
