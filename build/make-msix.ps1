<#
.SYNOPSIS
  Builds the Microsoft Store package (MSIX) from the publish folder.

.DESCRIPTION
  Stages the published app with the Store logos, fills in build/msix/AppxManifest.xml, builds the
  resource index (so Windows picks the right logo size for the taskbar and Start) and packs it with
  MakeAppx from the Windows SDK. The package is left unsigned on purpose: the Microsoft Store signs
  it when it is published, and that signature is what keeps the "unknown publisher" warning away.

  The identity values must match Partner Center > your app > Product management > Product identity.
  Without them the script still builds a package (useful to check the build), but Partner Center
  will refuse to accept it.

.EXAMPLE
  .\build\make-msix.ps1 -Version 2.1.0 -SourceDir bin\Release\net48\publish -OutFile store\StealthPDF-2.1.0.msix `
      -IdentityName 12345Example.StealthPDF -Publisher "CN=1A2B3C4D-..." -PublisherDisplayName "Example"
#>
param(
  [Parameter(Mandatory)] [string] $Version,
  [Parameter(Mandatory)] [string] $SourceDir,
  [Parameter(Mandatory)] [string] $OutFile,
  [string] $IdentityName = "StealthPDF.Preview",
  [string] $Publisher = "CN=StealthPDF Preview",
  [string] $PublisherDisplayName = "StealthPDF"
)

$ErrorActionPreference = "Stop"
Set-StrictMode -Version Latest

if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Version '$Version' is not X.Y.Z" }
# The Store requires the fourth part of a package version to be 0.
$pkgVersion = "$Version.0"

if ($IdentityName -notmatch '^[A-Za-z0-9.\-]{3,50}$') { throw "IdentityName '$IdentityName' is not a valid package name" }
if ($Publisher -notmatch '^CN=') { throw "Publisher must start with CN= (copy it from Partner Center)" }
if ([string]::IsNullOrWhiteSpace($PublisherDisplayName)) { throw "PublisherDisplayName is empty" }
if (-not (Test-Path "$SourceDir\StealthPDF.exe")) { throw "No StealthPDF.exe in $SourceDir" }

# Newest Windows SDK tools on the machine (the GitHub Windows runners have several).
$kits = "${env:ProgramFiles(x86)}\Windows Kits\10\bin"
$sdkBin = Get-ChildItem $kits -Directory -ErrorAction SilentlyContinue |
  Where-Object { $_.Name -match '^10\.' -and (Test-Path "$($_.FullName)\x64\makeappx.exe") } |
  Sort-Object { [version]$_.Name } -Descending | Select-Object -First 1
if (-not $sdkBin) { throw "Windows SDK MakeAppx not found under $kits" }
$makeappx = "$($sdkBin.FullName)\x64\makeappx.exe"
$makepri  = "$($sdkBin.FullName)\x64\makepri.exe"
Write-Host "Using Windows SDK $($sdkBin.Name)"

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$staging = Join-Path ([System.IO.Path]::GetTempPath()) ("stealthpdf-msix-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Force $staging | Out-Null
try {
  # App files, without the source archive and debug symbols (they are published separately).
  Copy-Item "$SourceDir\*" $staging -Recurse -Force
  Get-ChildItem $staging -Recurse -Include *.pdb, *-src.zip -File | Remove-Item -Force

  Copy-Item "$here\msix\Assets" "$staging\Assets" -Recurse -Force

  # XML-escape the values so a stray & or quote can't break the manifest.
  function Esc([string]$s) { [System.Security.SecurityElement]::Escape($s) }
  $manifest = Get-Content "$here\msix\AppxManifest.xml" -Raw
  $manifest = $manifest.Replace('@@IDENTITY_NAME@@', (Esc $IdentityName)).
                        Replace('@@PUBLISHER@@', (Esc $Publisher)).
                        Replace('@@PUBLISHER_DISPLAY_NAME@@', (Esc $PublisherDisplayName)).
                        Replace('@@VERSION@@', $pkgVersion)
  if ($manifest -cmatch '@@[A-Z_]+@@') { throw "Manifest still has an unfilled token: $($Matches[0])" }
  $null = [xml]$manifest   # fail here, not in MakeAppx, if the result isn't valid XML
  Set-Content "$staging\AppxManifest.xml" $manifest -Encoding UTF8

  # Resource index: maps Assets\Square44x44Logo.png to the scale/targetsize variants.
  # The config lives outside the staging folder so it isn't indexed or packed itself.
  $priConfig = Join-Path ([System.IO.Path]::GetTempPath()) ("stealthpdf-priconfig-" + [guid]::NewGuid().ToString("N") + ".xml")
  & $makepri createconfig /cf $priConfig /dq en-US /pv 10.0.0 /o | Out-Host
  if ($LASTEXITCODE -ne 0) { throw "makepri createconfig failed ($LASTEXITCODE)" }
  & $makepri new /pr $staging /cf $priConfig /mn "$staging\AppxManifest.xml" /of "$staging\resources.pri" /o | Out-Host
  if ($LASTEXITCODE -ne 0) { throw "makepri new failed ($LASTEXITCODE)" }
  Remove-Item $priConfig -Force -ErrorAction SilentlyContinue

  $outDir = Split-Path -Parent $OutFile
  if ($outDir) { New-Item -ItemType Directory -Force $outDir | Out-Null }
  & $makeappx pack /d $staging /p $OutFile /o | Out-Host
  if ($LASTEXITCODE -ne 0) { throw "MakeAppx pack failed ($LASTEXITCODE)" }

  Write-Host "Built $OutFile (package version $pkgVersion, identity $IdentityName)"
}
finally {
  Remove-Item $staging -Recurse -Force -ErrorAction SilentlyContinue
}
