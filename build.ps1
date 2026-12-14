# Builds bin\DesktopIconKeeper.exe with the .NET Framework C# compiler that ships with Windows.
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
New-Item -ItemType Directory -Force "$here\bin" | Out-Null
# A running copy locks the exe; stop it first (install.ps1 starts it again).
Get-Process DesktopIconKeeper -ErrorAction SilentlyContinue | Stop-Process -Force
& $csc /nologo /target:winexe /optimize+ /platform:anycpu `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:Microsoft.CSharp.dll /r:System.Core.dll /r:System.Web.Extensions.dll `
    "/out:$here\bin\DesktopIconKeeper.exe" "$here\DesktopIconKeeper.cs"
if ($LASTEXITCODE -ne 0) { throw "build failed" }
Write-Output "built $here\bin\DesktopIconKeeper.exe"
