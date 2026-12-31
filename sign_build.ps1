# Signs files with a real code signing certificate from your Windows certificate store.
# Without one the build stays unsigned: a home-made certificate does not change what Windows shows.
param(
    [Parameter(Mandatory = $true)][string]$TargetFiles,
    [Parameter(Mandatory = $true)][string]$Thumbprint,
    [string]$TimestampServer = "http://timestamp.digicert.com"
)
$ErrorActionPreference = "Stop"
$cert = Get-ChildItem Cert:\CurrentUser\My -CodeSigningCert | Where-Object Thumbprint -eq $Thumbprint
if (-not $cert) { throw "No code signing certificate with this thumbprint was found." }
foreach ($file in $TargetFiles -split ';' | Where-Object { $_ }) {
    $result = Set-AuthenticodeSignature -FilePath $file -Certificate $cert -HashAlgorithm SHA256 -TimestampServer $TimestampServer
    if ($result.Status -ne "Valid") { throw "Signing failed for ${file}: $($result.StatusMessage)" }
    Write-Host "[SIGN] $(Split-Path -Leaf $file)"
}
