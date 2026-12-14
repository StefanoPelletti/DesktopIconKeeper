# Stops the keeper and removes it from startup. Saved layouts in local\ are kept.
$lnk = Join-Path ([Environment]::GetFolderPath('Startup')) 'DesktopIconKeeper.lnk'
Get-Process DesktopIconKeeper -ErrorAction SilentlyContinue | Stop-Process -Force
if (Test-Path $lnk) { Remove-Item $lnk; Write-Output "removed $lnk" }
Write-Output 'stopped'
