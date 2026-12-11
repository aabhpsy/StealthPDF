$ErrorActionPreference = 'Stop'
$version = $env:ChocolateyPackageVersion

# The release ships an Inno Setup installer that installs per user (no admin rights) into
# %LOCALAPPDATA%\Programs\StealthPDF, with the TWAIN helper folder beside the EXE. Run it silently
# rather than copying a lone EXE, which would leave scanning without its helper.
$packageArgs = @{
    packageName    = $env:ChocolateyPackageName
    fileType       = 'exe'
    url64bit       = "https://github.com/aabhpsy/StealthPDF/releases/download/v$version/StealthPDF-Setup-$version.exe"
    checksum64     = 'REPLACE_HASH'
    checksumType64 = 'sha256'
    silentArgs     = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-'
    validExitCodes = @(0)
}

Install-ChocolateyPackage @packageArgs
