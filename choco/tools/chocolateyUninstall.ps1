$ErrorActionPreference = 'Stop'

# Inno Setup writes its uninstaller next to the app. Run it silently; it removes the shortcuts,
# the file association and the install folder (user data such as saved signatures is kept).
$uninstaller = Join-Path $env:LOCALAPPDATA 'Programs\StealthPDF\unins000.exe'
if (Test-Path $uninstaller) {
    Start-Process -FilePath $uninstaller -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -Wait
}
