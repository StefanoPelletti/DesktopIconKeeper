# Builds the keeper (if needed), starts it at every logon via a Startup-folder shortcut, and starts it now.
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$exe = "$here\bin\DesktopIconKeeper.exe"
if (-not (Test-Path $exe)) { & "$here\build.ps1" }

$lnk = Join-Path ([Environment]::GetFolderPath('Startup')) 'DesktopIconKeeper.lnk'
$sh = New-Object -ComObject WScript.Shell
$s = $sh.CreateShortcut($lnk)
$s.TargetPath = $exe
$s.WorkingDirectory = "$here\bin"
$s.Description = 'Keeps the same desktop icon layout on every screen setup'
$s.Save()
Write-Output "startup shortcut: $lnk"

# Start through Explorer (like a double-click) so it doesn't belong to this terminal
if (-not (Get-Process DesktopIconKeeper -ErrorAction SilentlyContinue)) { explorer.exe $exe }
Start-Sleep -Seconds 1
Get-Process DesktopIconKeeper | Select-Object Id, Path
