# Makes the package for the Microsoft Store from dist\KoraKagaz_win-x64 (run publish_release.bat first).
# It is not signed here: Microsoft signs it in the Store. Needs the Windows SDK (makeappx.exe).
param(
    [string]$Name = "SmartestYeoman.KoraKagaz",
    [string]$Publisher = "CN=SmartestYeoman",
    [string]$PublisherName = "SmartestYeoman"
)
$ErrorActionPreference = "Stop"
$root = (Resolve-Path "$PSScriptRoot\..\..").Path
$app = "$root\dist\KoraKagaz_win-x64"
if (-not (Test-Path "$app\KoraKagaz.exe")) { throw "Run publish_release.bat first." }
$makeappx = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\10.*\x64\makeappx.exe" -ErrorAction SilentlyContinue | Sort-Object { [version]$_.Directory.Parent.Name } | Select-Object -Last 1
if (-not $makeappx) { throw "makeappx.exe was not found. Install the Windows SDK." }

$version = ([xml](Get-Content "$root\KoraKagaz.csproj" -Raw)).SelectSingleNode("//Version").InnerText + ".0"
$stage = "$root\dist\msix"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
Copy-Item $app $stage -Recurse
Copy-Item "$PSScriptRoot\Assets" "$stage\Assets" -Recurse
Copy-Item "$root\LICENSE", "$root\THIRD_PARTY_NOTICES.md" $stage
Copy-Item "$root\LICENSES" "$stage\LICENSES" -Recurse
(Get-Content "$PSScriptRoot\AppxManifest.xml" -Raw).Replace("{NAME}", $Name).Replace("{PUBLISHER_NAME}", $PublisherName).Replace("{PUBLISHER}", $Publisher).Replace("{VERSION}", $version) |
    Set-Content "$stage\AppxManifest.xml" -Encoding utf8
$out = "$root\dist\KoraKagaz_v$($version -replace '\.0$')_x64.msix"
& $makeappx.FullName pack /d $stage /p $out /o
if ($LASTEXITCODE) { throw "makeappx failed with code $LASTEXITCODE." }
Write-Host "[OK] $out"
