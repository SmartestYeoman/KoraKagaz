[CmdletBinding(PositionalBinding = $false)]
param(
    [Parameter(Mandatory = $true)]
    [string]$TargetFiles,
    [string]$Thumbprint = "",
    [string]$PfxPath = "",
    [string]$ExportCerPath = "",
    [switch]$TrustLocally
)

$ErrorActionPreference = "Stop"
$Subject = "CN=SmartestYeoman, O=KoraKagaz, OU=Contributor: Gemini"
$FriendlyName = "SmartestYeoman - KoraKagaz Code Signing (Contributor: Gemini)"

function Get-OrCreateSigningCert {
    if ($PfxPath) {
        if (-not (Test-Path $PfxPath)) { throw "PFX file not found: $PfxPath" }
        $pw = Read-Host "Enter PFX password" -AsSecureString
        return New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($PfxPath, $pw)
    }

    if ($Thumbprint) {
        $c = Get-ChildItem "Cert:\CurrentUser\My" | Where-Object { $_.Thumbprint -eq $Thumbprint -and $_.HasPrivateKey } | Select-Object -First 1
        if (-not $c) { throw "Certificate with thumbprint $Thumbprint not found in Cert:\CurrentUser\My." }
        return $c
    }

    $existing = Get-ChildItem "Cert:\CurrentUser\My" |
        Where-Object {
            $_.HasPrivateKey -and
            $_.Subject -like "*CN=SmartestYeoman*" -and
            $_.Subject -like "*KoraKagaz*" -and
            $_.NotAfter -gt (Get-Date).AddDays(30) -and
            ($_.EnhancedKeyUsageList | Where-Object { $_.ObjectId -eq "1.3.6.1.5.5.7.3.3" })
        } |
        Sort-Object NotAfter -Descending |
        Select-Object -First 1

    if ($existing) {
        Write-Host "[SIGN] Using existing code-signing certificate: $($existing.Subject) (Thumbprint: $($existing.Thumbprint))"
        return $existing
    }

    Write-Host "[SIGN] Creating self-signed SHA-256 Code Signing certificate for '$Subject'..."
    $created = New-SelfSignedCertificate `
        -Type CodeSigningCert `
        -Subject $Subject `
        -FriendlyName $FriendlyName `
        -CertStoreLocation "Cert:\CurrentUser\My" `
        -HashAlgorithm SHA256 `
        -KeyLength 2048 `
        -KeyExportPolicy Exportable `
        -NotAfter (Get-Date).AddYears(5)

    Write-Host "[SIGN] Created certificate Thumbprint: $($created.Thumbprint)"
    return $created
}

$cert = Get-OrCreateSigningCert
try {
    if ($ExportCerPath) {
        $cerDir = Split-Path -Parent $ExportCerPath
        if ($cerDir -and -not (Test-Path $cerDir)) { New-Item -ItemType Directory -Path $cerDir -Force | Out-Null }
        Export-Certificate -Cert $cert -FilePath $ExportCerPath -Force | Out-Null
        Write-Host "[SIGN] Exported public certificate to: $ExportCerPath"
    }

    if ($TrustLocally) {
        # Install public cert into CurrentUser Trusted Root + Trusted Publishers (no Admin prompt needed)
        foreach ($storeName in @("Root", "TrustedPublisher")) {
            $store = New-Object System.Security.Cryptography.X509Certificates.X509Store($storeName, "CurrentUser")
            try {
                $store.Open("ReadWrite")
                $already = $store.Certificates | Where-Object { $_.Thumbprint -eq $cert.Thumbprint }
                if (-not $already) {
                    $pubOnly = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2(,$cert.Export("Cert"))
                    try { $store.Add($pubOnly) } finally { $pubOnly.Dispose() }
                    Write-Host "[SIGN] Added public certificate to CurrentUser\$storeName"
                }
            }
            finally { $store.Close(); $store.Dispose() }
        }
    }

    $fileList = @($TargetFiles -split ';' | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne "" })
    if ($fileList.Count -eq 0) { throw "No target files provided to -TargetFiles." }
    foreach ($f in $fileList) {
        if (-not (Test-Path $f)) { throw "File to sign not found: $f" }
        $full = (Resolve-Path $f).Path

        $res = $null
        try {
            $res = Set-AuthenticodeSignature -FilePath $full -Certificate $cert -HashAlgorithm SHA256 -TimestampServer "http://timestamp.digicert.com"
            if ($null -eq $res -or $null -eq $res.SignerCertificate -or $null -eq $res.TimeStamperCertificate -or $res.Status -in @("HashMismatch", "NotSigned", "NotSupportedFileFormat", "Incompatible")) {
                throw "Timestamp server unavailable"
            }
        }
        catch {
            Write-Host "[SIGN] Timestamp server unavailable (offline); signing locally with SHA-256..."
            $res = Set-AuthenticodeSignature -FilePath $full -Certificate $cert -HashAlgorithm SHA256
        }

        $verify = Get-AuthenticodeSignature -FilePath $full
        # Self-signed certificates without -TrustLocally report Status=UnknownError (untrusted root) even when the signature & hash are valid.
        $isSelfSignedUntrustedRoot = ($verify.Status -eq "UnknownError" -and $null -ne $verify.SignerCertificate -and $verify.SignerCertificate.Thumbprint -eq $cert.Thumbprint)
        if ($null -eq $verify.SignerCertificate -or ($verify.Status -ne "Valid" -and -not $isSelfSignedUntrustedRoot)) {
            throw "Authenticode signing failed for $full (Status: $($verify.Status) - $($verify.StatusMessage))"
        }
        $tsNote = if ($null -ne $verify.TimeStamperCertificate) { "Timestamped" } else { "Local (no TSA)" }
        Write-Host "[SIGN] Signed: $(Split-Path -Leaf $full) | Signer: $($verify.SignerCertificate.Subject) | $tsNote | Status: $($verify.Status)"
    }
}
finally {
    if ($PfxPath -and $null -ne $cert) { $cert.Dispose() }
}
